using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using NexusPipeline.Platform.Networking;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Maintenance;

[SupportedOSPlatform("windows")]
internal sealed class MaintenanceStartupServer : IDisposable
{
    private readonly MaintenanceStartupBinding _binding;
    private readonly NamedPipeServerStream _pipe;
    private MaintenanceStartupChallenge? _challenge;
    internal MaintenanceStartupChallenge Challenge => _challenge ?? throw Invalid();
    private NativeClientBinding? _peer;
    private ProcessIdentity? _host;
    private MaintenanceStartupReply? _reply;
    private int _used;
    internal string PipeName { get; } = "NexusMaintenanceStartup-" + Guid.NewGuid().ToString("N");

    internal MaintenanceStartupServer(MaintenanceStartupBinding binding)
    {
        MaintenanceStartupFrames.Require(binding); _binding = binding;
        _pipe = new(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
    }

    internal async Task<MaintenanceStartupReply> ReceivePreparedAsync(MaintenanceStartupJob actualJob,
        ProcessIdentity actualHost, MaintenanceRegisteredActor actor, CancellationToken cancellation, MaintenanceStartupInputs? restored)
    {
        if (Interlocked.Exchange(ref _used, 1) != 0) throw Invalid();
        RequireMember(actualJob, actualHost);
        var peer = new NativeClientBinding(actualHost);
        try
        {
            await AwaitConnectionAsync(actualJob, actualHost, cancellation).ConfigureAwait(false);
            RequirePeer(peer, actualHost);
            if (actualHost.IsElevated != ProcessIdentityReader.Read(Environment.ProcessId).IsElevated) throw Invalid();
            using var candidateJob = actualJob.RetainSuccessorJob(actualHost);
            using var helperJob = actor.RetainJobQuery(restored);
            _challenge = MaintenanceStartupFrames.Challenge(_binding, candidateJob.ExportValue, helperJob.ExportValue);
            await MaintenanceStartupFrames.WriteAsync(_pipe, MaintenanceStartupFrames.Encode(_challenge), cancellation).ConfigureAwait(false);
            await MaintenanceStartupOrigin.AcknowledgeSuccessorAsync(_pipe, actualJob, candidateJob, peer, actualHost, cancellation).ConfigureAwait(false);
            var echo = new byte[8]; await _pipe.ReadExactlyAsync(echo, cancellation).ConfigureAwait(false);
            using var retainedHelper = MaintenanceJobQuery.Receive(peer, actualHost, BinaryPrimitives.ReadInt64LittleEndian(echo));
            helperJob.RequireSameObject(retainedHelper);
            if (restored is null) actor.RequireBound(); else actor.RequireRestoredBound(restored);
            RequirePeer(peer, actualHost);
            await _pipe.WriteAsync(new byte[] { 1 }, cancellation).ConfigureAwait(false);
            await _pipe.FlushAsync(cancellation).ConfigureAwait(false);
            var reply = MaintenanceStartupFrames.ReadReply(await MaintenanceStartupFrames.ReadAsync(_pipe, cancellation).ConfigureAwait(false));
            if (reply.Binding != _binding || reply.Nonce != _challenge.Nonce) throw Invalid();
            RequirePeer(peer, actualHost); RequireMember(actualJob, actualHost);
            _host = actualHost; _reply = reply; _peer = peer;
            return reply;
        }
        catch { peer.Dispose(); throw; }
    }

    private async Task AwaitConnectionAsync(MaintenanceStartupJob job, ProcessIdentity host, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var pending = _pipe.WaitForConnectionAsync(deadline.Token);
        var root = new OwnedWorkerIdentity(host.ProcessId, host.CreatedAtUtc, host.ImagePath, host.ImageSha256,
            host.UserSid, host.IsElevated, _binding.InstanceId, _binding.HandoffId);
        while (!pending.IsCompleted)
        {
            if (await job.AwaitRootAsync(root, TimeSpan.FromMilliseconds(100)).ConfigureAwait(false) is null) continue;
            deadline.Cancel();
            try { await pending.ConfigureAwait(false); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            throw new IOException("maintenance_candidate_exited_before_connection");
        }
        await pending.ConfigureAwait(false);
    }

    internal MaintenanceStartupInventory VerifyCurrentPeer(MaintenanceStartupJob actualJob, MaintenanceStartupReply expected)
    {
        if (_host is null || _peer is null || _reply is null || !ReferenceEquals(_reply, expected)) throw Invalid();
        RequirePeer(_peer, _host);
        return RequireMember(actualJob, _host);
    }

    internal async Task ReleasePreparedAsync(MaintenanceStartupJob actualJob, MaintenanceStartupReply expected,
        StartupReceiptLease verifiedReceipt, NexusPipeline.Platform.Storage.Sqlite.NexusStateDatabase database, CancellationToken cancellation)
    {
        _ = VerifyCurrentPeer(actualJob, expected);
        verifiedReceipt.RequireCurrent(database, _binding);
        if (verifiedReceipt.Reference != expected.Receipt || verifiedReceipt.StartupGeneration != expected.StartupGeneration ||
            verifiedReceipt.Host != _host || verifiedReceipt.JobName != actualJob.Name) throw Invalid();
        actualJob.ReleasePreparedRoot(_host!);
        await _pipe.WriteAsync(new byte[] { 1 }, cancellation).ConfigureAwait(false);
        await _pipe.FlushAsync(cancellation).ConfigureAwait(false);
    }

    private void RequirePeer(NativeClientBinding peer, ProcessIdentity host)
    {
        if (!peer.IsLive || !GetNamedPipeClientProcessId(_pipe.SafePipeHandle, out var processId) || processId != host.ProcessId) throw Invalid();
    }

    private static MaintenanceStartupInventory RequireMember(MaintenanceStartupJob job, ProcessIdentity host)
    {
        var family = job.CapturePreparedFamily();
        if (family is not { TotalProcesses: 1, ActiveProcesses: 1 } || !family.LivingMembers.SequenceEqual([host])) throw Invalid();
        return family;
    }

    public void Dispose() { try { _pipe.Dispose(); } finally { _peer?.Dispose(); } }
    private static IOException Invalid() => new("maintenance_startup_host_unbound");

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int processId);
}

[SupportedOSPlatform("windows")]
internal static class MaintenanceStartupPeers
{
    internal static ProcessIdentity RequireHelper(MaintenanceBootstrapPayload bootstrap, string startupJob, RestoredStartupEvidence? restored)
    {
        bootstrap.RequireCurrent();
        var inputs = bootstrap.Inputs;
        var current = ProcessIdentityReader.Read(Environment.ProcessId);
        using var connection = DatabaseConnections.Open(inputs.Database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT w.process_id,w.created_file_time,w.image_path,w.image_sha256,w.user_sid,w.elevated,b.job_name " +
            "FROM main.journal_writers w LEFT JOIN main.journal_writer_jobs b USING(journal_id,writer_id) WHERE w.journal_id=$journal LIMIT 5;";
        command.Parameters.AddWithValue("$journal", inputs.Plan.JournalId.ToString("D"));
        var writers = new List<(ProcessIdentity Process, string? Job)>();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) writers.Add((new(rows.GetInt32(0), DateTime.FromFileTimeUtc(rows.GetInt64(1)),
                rows.GetString(2), rows.GetString(3), rows.GetString(4), rows.GetInt32(5) == 1), rows.IsDBNull(6) ? null : rows.GetString(6)));
        if ((restored is null ? writers.Count != 3 : writers.Count is not (3 or 4)) ||
            writers.Count(item => item.Process == current && item.Job == startupJob) != 1) throw Invalid();
        if (restored is not null)
        {
            restored.RequireCurrent(); restored.RequireHost(current);
            if (restored.Bound.Plan.JournalId != inputs.Plan.JournalId) throw Invalid();
        }
        var helper = writers.SingleOrDefault(item => StringComparer.OrdinalIgnoreCase.Equals(item.Process.ImagePath, bootstrap.HelperPath));
        if (helper.Process is null || helper.Job is null || helper.Process.UserSid != current.UserSid ||
            helper.Process.IsElevated != current.IsElevated) throw Invalid();
        bootstrap.RequireHelper(helper.Process);
        if (restored is not null && (helper.Process != restored.Helper.Writer.Process || helper.Job != restored.Helper.JobName)) throw Invalid();
        using var peer = new Networking.NativeClientBinding(helper.Process);
        if (!peer.IsLive) throw Invalid();
        return helper.Process;
    }
    private static IOException Invalid() => new("maintenance_startup_producers_unbound");
}
