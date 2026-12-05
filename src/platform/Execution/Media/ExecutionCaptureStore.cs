using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Records;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Media;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;
using System.Collections.Immutable;
using NexusPipeline.Platform.Serialization.Protocol;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
internal sealed class ExecutionCaptureStore(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
    InstanceLease lease, ExecutionCaptureBinding binding, ExecutionTimeBudget budget, ITargetPersistenceObserver? observer)
{
    private ExecutionValuesInterpreterImage? _image;
    private AttemptWriterState? _sourceState;
    private ProcessIdentity? _nativeRoot;
    private string? _sourceDigest;
    private int _childSequence;
    private bool _kernelHelper;
    private bool _published;

    internal bool HasSource => _sourceDigest is not null;

    internal bool Source(PcWindowFacts window, OwnedWorkerIdentity primary) => lease.PublishExecution(() =>
    {
        var state = ReadState();
        if (window.Binding.StepId != binding.Primary.StepId) throw Invalid();
        _kernelHelper = true;
        SetSource(state, primary, state.Total.CaptureRuntime?.Broker ?? throw Invalid(), window);
        return true;
    });

    internal bool Source(PreparedCaptureContext android, OwnedWorkerIdentity primary) => android.Use(facts => lease.PublishExecution(() =>
    {
        var state = ReadState();
        if (android.Primary != binding.Primary) throw Invalid();
        var target = state.Total.Steps.Single(step => step.StepId == binding.Primary.StepId).Target?.Android ?? throw Invalid();
        var tool = target.Driver == "genericAdb" ? target.Tool : state.Total.CaptureRuntime?.Broker ?? throw Invalid();
        SetSource(state, primary, tool, facts);
        return true;
    }));

    private void SetSource<T>(AttemptWriterState state, OwnedWorkerIdentity primary, ExecutionValuesInterpreterImage image, T facts)
    {
        if (HasSource) throw Invalid();
        RequireNewEffect(state, primary);
        _image = image;
        _sourceState = state;
        _sourceDigest = Digest(new { binding, facts });
        observer?.Reached(TargetPersistencePoint.CaptureSourcePublished, binding);
    }

    internal void Root(OwnedWorkerJob helper, OwnedWorkerIdentity native, OwnedWorkerIdentity primary) => lease.PublishExecution(() =>
    {
        if (!HasSource || _nativeRoot is not null || _image is not { } image || helper.Name != binding.HelperJobName ||
            native.InstanceId != instance.InstanceId || native.AttemptId != binding.Primary.AttemptId)
            throw Invalid();
        var root = Identity(native);
        using var process = JobNative.OpenProcess(0x101000, false, native.ProcessId);
        if (!helper.ContainsTargetHandle(process) || helper.GetAccounting() is not { ActiveProcesses: 1, TotalProcesses: 1 } ||
            !StringComparer.OrdinalIgnoreCase.Equals(root.ImagePath, image.Path))
            throw Invalid();
        var matches = _kernelHelper
            ? root.ImageSha256.Length == 0 && ProcessIdentityReader.ReadKernel(process, native.ProcessId) == KernelProcessIdentity.From(root)
            : root.ImageSha256 == image.Sha256 && ProcessIdentityReader.ReadMetadata(process, native.ProcessId) == ProcessIdentityMetadata.From(root);
        if (!matches) throw new IOException("execution_capture_native_root_unbound");
        RequireNewEffect(_sourceState ?? throw Invalid(), primary);
        _nativeRoot = root;
        observer?.Reached(TargetPersistencePoint.CaptureRootPublished, binding);
    });

    internal void AdmitChildWrite(OwnedWorkerJob helper, CaptureChildLease child, OwnedWorkerIdentity primary,
        Func<CancellationToken, Task> write, TimeSpan remaining, CancellationToken cancellation)
    {
        if (remaining <= TimeSpan.Zero || remaining > TimeSpan.FromSeconds(5)) throw Invalid();
        lease.PublishExecution(() =>
        {
            if (_nativeRoot is null || helper.Name != binding.HelperJobName || child.Binding != binding ||
                child.Sequence != _childSequence + 1) throw Invalid();
            child.RequireAwaitingMember(helper);
            RequireNewEffect(_sourceState ?? throw Invalid(), primary);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(remaining);
            deadline.Token.ThrowIfCancellationRequested();
            write(deadline.Token).WaitAsync(deadline.Token).GetAwaiter().GetResult();
            _childSequence = child.Sequence;
        });
    }

    internal bool Collected(OwnedWorkerIdentity? root, OwnedTargetInventory stopped, IReadOnlyList<CapturePngSpool> frames,
        string reason, IExecutionCaptureProcess owner) => lease.PublishExecution(() =>
    {
        if (_published) return true;
        if (_sourceDigest is not { } source || owner.JobName != binding.HelperJobName || stopped.ActiveProcesses != 0 ||
            frames.Count > ExecutionCaptureInputs.MaximumBatchFrames || _nativeRoot is null && frames.Count != 0 ||
            _nativeRoot is { } admitted && (root is null || admitted != Identity(root) || !stopped.AllFamily.Contains(admitted)))
            throw Invalid();
        var state = ReadState();
        _ = new StepEvidenceReader(instance, database, contracts).ClosureReference(binding.Primary);
        if (frames.Count != 0)
        {
            using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
            using var transaction = DatabaseConnections.BeginRead(connection);
            if (ExecutionCancellationRows.Read(connection, transaction, state.Journal, state.Attempt) is not null)
            { frames = []; reason = "execution_capture_context_closed"; }
            else ExecutionCaptureProjection.RequireCapturedPublicationInside(connection, transaction, state, state.Latest, binding);
            transaction.Commit();
        }
        if (frames.Count != 0 && budget.Read().Remaining == TimeSpan.Zero)
        { frames = []; reason = "execution_capture_deadline"; }
        try { Publish(state, frames, source, reason, owner); }
        catch (IOException error) when (frames.Count != 0 && error.Message == "execution_capture_deadline")
        { Publish(state, [], source, "execution_capture_deadline", owner); }
        _published = true;
        observer?.Reached(TargetPersistencePoint.CaptureCollectedAppended, binding);
        return true;
    });

    private void Publish(AttemptWriterState state, IReadOnlyList<CapturePngSpool> frames, string source, string reason,
        IExecutionCaptureProcess owner)
    {
        var primary = binding.Primary;
        var location = RunFileLocation.FromJournal(instance, database, contracts, primary.ParentJournalId) ?? throw Invalid();
        var existing = RunImageIndex.Read(instance, primary.RunId, primary.AttemptId);
        if (existing.Any(item => item.Item.Key.CaptureId == binding.CaptureId)) throw Invalid();
        var invocation = ExecutionInvocationCodec.OrdinalForJob(state.Latest.Root, primary.StepId, primary.JobName);
        var images = new List<IndexedRunImage>();
        var staged = new List<(string Staging, string Target)>();
        var installed = new List<string>();
        var published = false;
        try
        {
            if (frames.Count == 0) Add(binding.CaptureId, null, null, null, null, null);
            else
            {
                var directory = location.Screenshots(instance);
                Directory.CreateDirectory(directory);
                var stem = Path.GetFileName(RunFileLocation.ArtifactStem(instance, database, contracts, primary, state.Total));
                long bytes = 0;
                var ordinal = 0;
                for (var index = 0; index < frames.Count; index++)
                {
                    owner.RequireFramePublication();
                    string target;
                    do
                    {
                        target = Path.Combine(directory, FormattableString.Invariant($"{stem}_{++ordinal:D3}.png"));
                    } while (ordinal < 999 && File.Exists(target));
                    if (ordinal > 999 || ordinal == 999 && File.Exists(target)) throw Invalid();
                    var staging = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    staged.Add((staging, target));
                    var value = frames[index].WritePng(staging);
                    bytes = checked(bytes + value.Size);
                    if (bytes > ExecutionCaptureInputs.MaximumBatchBytes) throw Invalid();
                    Add(CaptureFramePolicy.FrameId(binding.CaptureId, index), Path.GetRelativePath(instance.RuntimeRoot, target).Replace('\\', '/'),
                        value.Image.Width, value.Image.Height, value.Size, value.Sha256);
                }
                owner.RequireFramePublication();
            }
            using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: false);
            using var transaction = connection.BeginTransaction();
            foreach (var image in images) RunImageIndex.Index(connection, transaction, image);
            foreach (var (staging, target) in staged)
            {
                File.Move(staging, target);
                installed.Add(target);
            }
            transaction.Commit();
            published = true;
        }
        finally
        {
            foreach (var item in staged) if (File.Exists(item.Staging)) File.Delete(item.Staging);
            if (!published) foreach (var target in installed) File.Delete(target);
        }

        void Add(Guid frameId, string? path, int? width, int? height, long? size, string? imageDigest)
        {
            var key = new RunImageKey(primary.RunId, primary.AttemptId, primary.StepId, frameId);
            var root = _nativeRoot is null ? null : Digest(_nativeRoot);
            var outcome = path is null ? RunImageOutcome.Unavailable : RunImageOutcome.Captured;
            var result = Digest(new { key, outcome, reason, size, imageDigest, source, root });
            images.Add(new(new(existing.Count + images.Count, key, outcome, reason, width, height, source, root, result, imageDigest, size)
            { InvocationOrdinal = invocation }, path));
        }
    }

    private void RequireNewEffect(AttemptWriterState state, OwnedWorkerIdentity primary)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        if (budget.Read().Remaining == TimeSpan.Zero) throw new IOException("execution_capture_deadline");
        ExecutionCaptureProjection.RequireNewEffectInside(connection, transaction, state, state.Latest, binding);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT process_id,created_file_time,image_path,image_sha256,user_sid,elevated FROM main.journal_writer_job_roots " +
            "WHERE journal_id=$journal AND writer_id=$writer AND job_name=$job;";
        command.Parameters.AddWithValue("$journal", binding.Primary.ParentJournalId.ToString("D"));
        command.Parameters.AddWithValue("$writer", binding.Primary.WriterId.ToString("D"));
        command.Parameters.AddWithValue("$job", binding.Primary.JobName);
        using var row = command.ExecuteReader();
        if (primary.InstanceId != instance.InstanceId || primary.AttemptId != binding.Primary.AttemptId || !row.Read() ||
            Identity(primary) != new ProcessIdentity(row.GetInt32(0), DateTime.FromFileTimeUtc(row.GetInt64(1)),
                row.GetString(2), row.GetString(3), row.GetString(4), row.GetBoolean(5))) throw Invalid();
        row.Dispose();
        transaction.Commit();
    }

    private AttemptWriterState ReadState()
    {
        lease.VerifyHeld(instance);
        var state = AttemptWriterState.Read(instance, database, contracts, binding.Primary.ParentJournalId);
        if (state.Latest.Revision != state.Journal.Revision) throw Invalid();
        return state;
    }

    private static ProcessIdentity Identity(OwnedWorkerIdentity value) =>
        new(value.ProcessId, value.CreatedAtUtc, value.ImagePath, value.ImageSha256, value.UserSid, value.IsElevated);
    private static string Digest<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    private static IOException Invalid() => new("execution_capture_owner_unbound");
}

[SupportedOSPlatform("windows")]
internal static class ExecutionCaptureStarter
{
    internal static OwnedWorkerIdentity Start(OwnedWorkerJob helper, OwnedWorkerJob main, OwnedPreviewJob? preview,
        string executable, IReadOnlyList<string> arguments, string directory, Guid instanceId, Guid attemptId,
        Action<OwnedWorkerIdentity> admit, OwnedProcessOutput output) => preview is null
        ? helper.StartNested(main, executable, arguments, directory, instanceId, attemptId, admit, output)
        : helper.StartPreview(preview, executable, arguments, directory, instanceId, attemptId, admit, output);
}

[SupportedOSPlatform("windows")]
internal sealed class PreparedCaptureContext
{
    private readonly AndroidControlStore _owner;
    private readonly AndroidCaptureFacts _facts;
    private readonly ExecutionValuesInterpreterImage _tool;
    private readonly ExecutionValuesInterpreterImage? _broker, _screenshotTool;
    private readonly ImmutableArray<string> _arguments;
    internal StepEvidenceBinding Primary { get; }

    internal PreparedCaptureContext(AndroidControlStore owner, StepEvidenceBinding primary,
        AndroidCaptureFacts facts, ExecutionTargetAndroid target, ExecutionValuesInterpreterImage? broker)
    {
        _owner = owner; Primary = primary; _facts = facts;
        _tool = Copy(target.Tool); _broker = broker is null ? null : Copy(broker);
        _screenshotTool = target.ScreenshotTool is { } screenshotTool ? Copy(screenshotTool) : null;
        if ((_facts.MuMu is null) != (_broker is null) || _facts.MuMu is null && _screenshotTool is not null)
            throw new IOException("execution_capture_android_unbound");
        _arguments = _facts.MuMu is null ? ExecutionAndroidCommands.DeriveFrozen(target, ExecutionAndroidAction.Screenshot).Arguments : [];
    }

    internal (AndroidCaptureFacts Facts, ExecutionValuesInterpreterImage Tool, ImmutableArray<string> Arguments) ReadFrozen() =>
        Use(facts => (facts, Copy(_tool), _arguments));

    internal (AndroidCaptureFacts Facts, ExecutionValuesInterpreterImage Broker, ExecutionValuesInterpreterImage Manager,
        ExecutionValuesInterpreterImage? Tool) ReadMuMuFrozen() => Use(facts =>
        facts.MuMu is null || _broker is null ? throw new IOException("execution_capture_android_unbound") :
            (facts, Copy(_broker), Copy(_tool), _screenshotTool is null ? null : Copy(_screenshotTool)));

    internal T Use<T>(Func<AndroidCaptureFacts, T> action) => _owner.UseCapture(this, () => action(_facts));
    internal ValueTask RequireCurrentAsync(CancellationToken cancellation) => _owner.RequireTargetAsync(cancellation, false);

    private static ExecutionValuesInterpreterImage Copy(ExecutionValuesInterpreterImage value) =>
        System.Text.Json.JsonSerializer.Deserialize<ExecutionValuesInterpreterImage>(
            NexusPipeline.Platform.Serialization.BoundedJson.Serialize(value, StepResultCodec.Options),
            StepResultCodec.Options) ?? throw new IOException("execution_capture_android_unbound");
}
