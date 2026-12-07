using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Composition;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using Xunit.Abstractions;
using static NexusPipeline.StorageTests.InitialRecoveryTests;
using NexusPipeline.Platform.Execution;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class RecoveryOwnershipTests(ITestOutputHelper output)
{
    [Theory(DisplayName = "Actual Host Recovers An Accepted Missing Initial Journal Only After Its Recorded Creator Stops")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequiresStoppedCreator(bool interruptRecoveryOwner)
    {
        using var fixture = await Fixture.Create("host");
        await fixture.StopRoot();
        if (interruptRecoveryOwner) await fixture.InterruptRecoveryOwner();
        var initialDb = fixture.Open();
        Assert.Equal(new WriterStopObservation(true, WriterState.Stopped), new OperationWriterStore(initialDb).Observe(fixture.JournalId));
        var accepted = new OperationRecoveryStore(initialDb).ReadOperationJournal(fixture.OperationId);
        Assert.Equal(fixture.JournalId, accepted.JournalId);
        Assert.Equal(JournalPhase.Prepared, accepted.Phase);
        var effects = new FileEffectOutbox(initialDb).Read(accepted.JournalId);
        Assert.Equal(FileEffectAction.InstallCandidate, Assert.Single(effects).Action);
        var journals = new OperationStateStore(fixture.Instance, new());
        Assert.ThrowsAny<IOException>(() => journals.Read(accepted.JournalId));
        var original = PhysicalObjectIdentity.Read(fixture.Target);
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        using var host = new OwnedWorkerJob();
        var identity = host.Start(Environment.GetEnvironmentVariable("NEXUS_TEST_HOST_EXE")!,
            ["serve", "--runtime-root", fixture.Instance.RuntimeRoot, "--port", port.ToString()], fixture.Root,
            fixture.Instance.InstanceId, Guid.NewGuid(), _ => { }, null);
        using var process = Process.GetProcessById(identity.ProcessId);
        using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(250) };
        var served = false;
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(10) && !process.HasExited)
        {
            try
            {
                using var response = await http.GetAsync($"http://127.0.0.1:{port}/control/v1/capabilities");
                response.EnsureSuccessStatusCode();
                using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
                Assert.Equal(fixture.Instance.InstanceId, body.RootElement.GetProperty("instanceId").GetGuid());
                served = true;
                break;
            }
            catch (HttpRequestException) { await Task.Delay(25); }
            catch (TaskCanceledException) { await Task.Delay(25); }
        }
        Assert.True(served);
        Assert.True(await host.StopAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0u, host.GetAccounting().ActiveProcesses);
        var database = fixture.Open();
        var registered = AssertRegistration(new(database), accepted, JournalPhase.Committed);
        new OperationStateRecoveryEvidence(fixture.Instance, journals, null).VerifyAll([registered]);
        AssertEffectsClosed(effects, new FileEffectOutbox(database).Read(registered.JournalId));
        Assert.Equal(original, PhysicalObjectIdentity.Read(fixture.Target));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(fixture.Target));
        var history = journals.ReadAllRevisions(registered.JournalId).Select(item => item.Export()).ToArray();
        using var lease = InstanceLease.Acquire(fixture.Instance, new());
        var roots = fixture.PayloadRoots;
        var index = RuntimeOperationRecovery.Recover(fixture.Instance, new(), database, lease, roots);
        Assert.True(index.Current.IsReady);
        Assert.Empty(index.Current.Isolations);
        Assert.Equal(history, journals.ReadAllRevisions(registered.JournalId).Select(item => item.Export()));
        output.WriteLine(JsonSerializer.Serialize(new { identity, served, registered.Phase, preservedTarget = fixture.Target,
            repeatedStartup = "ready", interruptRecoveryOwner, evidence = fixture.Report,
            scope = "Actual Host startup with a killed creator and no initial physical journal" }));
    }

    [Fact(DisplayName = "A Recorded Live Creator Cannot Be Declared Stopped By Acquiring A Separate Database Object")]
    public async Task RejectsLivingCreator()
    {
        using var fixture = await Fixture.Create("host");
        var database = fixture.Open();
        Assert.Equal(new WriterStopObservation(true, WriterState.Running), new OperationWriterStore(database).Observe(fixture.JournalId));
        AssertReadOnlyRefusal(fixture, database);
        await fixture.StopFamily();
    }

    [Fact(DisplayName = "A Stopped Creator With An Actually Live Registered Job Cannot Authorize Recovery")]
    public async Task RejectsLivingJobs()
    {
        using var fixture = await Fixture.Create("job");
        var name = fixture.Report.GetProperty("jobName").GetString()!;
        using var retained = OpenJobObjectW(4, false, name);
        Assert.False(retained.IsInvalid);
        using var current = Process.GetCurrentProcess();
        Assert.Equal(WriterState.Unknown, WriterStopEvidence.ObserveJob(name, current.SessionId + 1));
        await fixture.StopRoot();
        Assert.Equal(WriterState.Running, WriterStopEvidence.ObserveJob(name, current.SessionId));
        var database = fixture.Open();
        Assert.Equal(new WriterStopObservation(true, WriterState.Running), new OperationWriterStore(database).Observe(fixture.JournalId));
        AssertReadOnlyRefusal(fixture, database);
        await fixture.StopFamily();
        Assert.Equal(WriterState.Stopped, WriterStopEvidence.ObserveJob(name, current.SessionId));
        Assert.Equal(new WriterStopObservation(true, WriterState.Stopped), new OperationWriterStore(fixture.Open()).Observe(fixture.JournalId));
        output.WriteLine(JsonSerializer.Serialize(new { creatorExited = true, liveJobBlockedRecovery = true,
            job = fixture.Report.GetProperty("jobName").GetString(), completeFamilyStopped = true }));
    }

    [Fact(DisplayName = "A Disappeared Registered Job Name Cannot Stand In For Positive Writer Stop Evidence")]
    public async Task RejectsMissingJobs()
    {
        using var fixture = await Fixture.Create("job");
        var database = fixture.Open();
        Assert.Equal(new WriterStopObservation(true, WriterState.Running), new OperationWriterStore(database).Observe(fixture.JournalId));
        await fixture.StopFamily();
        var observed = new OperationWriterStore(database).Observe(fixture.JournalId);
        Assert.Equal(new WriterStopObservation(false, WriterState.Unknown), observed);
        AssertReadOnlyRefusal(fixture, database);
    }

    [Theory(DisplayName = "Missing Writer Evidence Is Rejected Read Only Instead Of Assuming A Stopped Creator")]
    [InlineData("missing")]
    [InlineData("hash")]
    [InlineData("path")]
    [InlineData("sid")]
    [InlineData("writer-id")]
    public async Task RequiresWriterEvidence(string fault)
    {
        using var fixture = await Fixture.Create("host");
        await fixture.StopRoot();
        using (var connection = NexusPipeline.TestFixtures.DatabaseFixtureConnection.Open($"Data Source={fixture.Report.GetProperty("DatabasePath").GetString()};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            var change = fault switch
            {
                "missing" => "DELETE FROM main.journal_writers",
                "hash" => "UPDATE main.journal_writers SET image_sha256='zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz'",
                "path" => "UPDATE main.journal_writers SET image_path='relative.exe'",
                "sid" => "UPDATE main.journal_writers SET user_sid='not-a-sid'",
                _ => "UPDATE main.journal_writers SET writer_id='00000000-0000-0000-0000-000000000000'"
            };
            command.CommandText = change + " WHERE journal_id=$journal;";
            command.Parameters.AddWithValue("$journal", fixture.JournalId.ToString("D"));
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        var database = fixture.Open();
        Assert.Equal(new WriterStopObservation(false, WriterState.Unknown), new OperationWriterStore(database).Observe(fixture.JournalId));
        AssertReadOnlyRefusal(fixture, database);
    }

    [Fact(DisplayName = "Recovery Cannot Use An Expired Exclusive Instance Lease")]
    public async Task RejectsExpiredLease()
    {
        using var fixture = await Fixture.Create("host");
        await fixture.StopRoot();
        var database = fixture.Open();
        var lease = InstanceLease.Acquire(fixture.Instance, new());
        lease.Dispose();
        var before = Fingerprints(fixture.Instance.RuntimeRoot);
        var recovery = (InstanceLease owner) => RuntimeOperationRecovery.Recover(fixture.Instance, new(), database, owner, fixture.PayloadRoots);
        Assert.Equal("runtime_exclusive_lease_required", Assert.Throws<IOException>(() => recovery(lease)).Message);
        Assert.Equal(before, Fingerprints(fixture.Instance.RuntimeRoot));
    }

    [Fact(DisplayName = "Process Stop Evidence Distinguishes The Current Kernel Identity From A Reused Pid")]
    public void BindsKernelIdentity()
    {
        var current = ProcessIdentityReader.Read(Environment.ProcessId);
        Assert.Equal(WriterState.Running, WriterStopEvidence.ObserveProcess(current));
        Assert.Equal(WriterState.Stopped, WriterStopEvidence.ObserveProcess(current with { CreatedAtUtc = current.CreatedAtUtc.AddTicks(1) }));
        using var process = Process.GetCurrentProcess();
        Assert.Equal(WriterState.Unknown, WriterStopEvidence.ObserveJob("Local\\foreign-job", process.SessionId));
    }

    private static void AssertReadOnlyRefusal(Fixture fixture, NexusStateDatabase database)
    {
        var registry = new OperationRecoveryStore(database);
        var accepted = registry.ReadOperationJournal(fixture.OperationId);
        Assert.Equal(fixture.JournalId, accepted.JournalId);
        var original = PhysicalObjectIdentity.Read(fixture.Target);
        var before = Fingerprints(fixture.Instance.RuntimeRoot);
        Assert.Equal("startup_journal_writer_stop_unconfirmed", Assert.Throws<IOException>(() => fixture.Open(admission: true)).Message);
        Assert.Equal(before, Fingerprints(fixture.Instance.RuntimeRoot));
        Assert.Equal(accepted.Revision, AssertRegistration(registry, accepted, JournalPhase.Prepared).Revision);
        var isolation = Assert.Single(registry.ReadSnapshot().Isolations);
        Assert.Equal(accepted.JournalId, isolation.JournalId);
        Assert.Equal(Assert.Single(accepted.ResourceKeys), isolation.ResourceKey);
        Assert.Equal(original, PhysicalObjectIdentity.Read(fixture.Target));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(fixture.Target));
    }

    private static void AssertEffectsClosed(IReadOnlyList<FileEffect> accepted, IReadOnlyList<FileEffect> completed)
    {
        Assert.Equal(accepted.Count, completed.Count);
        foreach (var effect in accepted)
        {
            var closed = Assert.Single(completed, item => item.JournalId == effect.JournalId && item.StepId == effect.StepId);
            Assert.NotNull(closed.ReceiptDigest);
            Assert.Equal(effect with { State = FileEffectState.NotExecuted, ReceiptDigest = closed.ReceiptDigest }, closed);
        }
    }

    private static string[] Fingerprints(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories)
        .Where(path => Path.GetFileName(path) != "instance.lock")
        .Where(path => !Path.GetRelativePath(root, path).StartsWith("diagnostics" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        .Order(StringComparer.Ordinal).Select(path => Path.GetRelativePath(root, path) + ":" + Fingerprint(path)).ToArray();

    private static string Fingerprint(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenJobObjectW(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, string name);

    private sealed class Fixture : IDisposable
    {
        private readonly OwnedWorkerJob _owner = new();
        private Process? _rootProcess;
        internal required string Root { get; init; }
        internal JsonElement Report { get; private set; }
        internal RuntimeInstance Instance => new InstanceRoot(new()).OpenExisting(Report.GetProperty("runtimeRoot").GetString()!);
        internal Guid JournalId => Report.GetProperty("journalId").GetGuid();
        internal Guid OperationId => Report.GetProperty("operationId").GetGuid();
        internal string Target => Report.GetProperty("target").GetString()!;
        internal PayloadApplyRoots PayloadRoots => Report.TryGetProperty("hostPayloadRoot", out var host)
            ? new(host.GetString()!, Report.GetProperty("extensionPayloadRoot").GetString()!)
            : new(Path.Combine(Root, "payload"), Path.Combine(Instance.RuntimeRoot, "extensions"));

        internal NexusStateDatabase Open(bool admission = false) => NexusStateDatabase.OpenExisting(Instance,
            Path.Combine(Instance.RuntimeRoot, "diagnostics", "inspection"),
            admission ? new DomainDatabaseInspection(Instance, new()) : null, null);

        internal static async Task<Fixture> Create(string mode)
        {
            var fixture = new Fixture { Root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, Guid.NewGuid().ToString("N")) };
            Directory.CreateDirectory(fixture.Root);
            var report = Path.Combine(fixture.Root, "accepted.json");
            try
            {
                var identity = fixture._owner.Start(Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE")!,
                    ["startup-journal", fixture.Root, mode, report], fixture.Root, Guid.NewGuid(), Guid.NewGuid(), _ => { }, null);
                fixture._rootProcess = Process.GetProcessById(identity.ProcessId);
                fixture.Report = await OwnedCrashProcess.ReadReportAsync(report, producerExited: () => fixture._rootProcess.HasExited);
                Assert.Equal("faultReady", fixture.Report.GetProperty("status").GetString());
                Assert.Equal(identity.ProcessId, fixture.Report.GetProperty("processId").GetInt32());
                Assert.Equal(fixture.Instance.InstanceId, fixture.Report.GetProperty("instanceId").GetGuid());
                return fixture;
            }
            catch { fixture.Dispose(); throw; }
        }

        internal async Task StopRoot()
        {
            _rootProcess!.Kill(entireProcessTree: false);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _rootProcess.WaitForExitAsync(deadline.Token);
        }

        internal async Task StopFamily() => Assert.True(await _owner.StopAsync(TimeSpan.FromSeconds(5)));

        internal async Task InterruptRecoveryOwner()
        {
            using var owner = new OwnedWorkerJob();
            var report = Path.Combine(Root, "recovery-owner.json");
            var identity = owner.Start(Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE")!,
                ["startup-recovery-owner", Instance.RuntimeRoot, report], Root, Instance.InstanceId, Guid.NewGuid(), _ => { }, null);
            using var process = Process.GetProcessById(identity.ProcessId);
            var ready = await OwnedCrashProcess.ReadReportAsync(report, producerExited: () => process.HasExited);
            Assert.Equal("faultReady", ready.GetProperty("status").GetString());
            Assert.Equal(identity.ProcessId, ready.GetProperty("processId").GetInt32());
            Assert.Equal(new WriterStopObservation(true, WriterState.Running), new OperationWriterStore(Open()).Observe(JournalId));
            process.Kill(entireProcessTree: false);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(deadline.Token);
            Assert.True(await owner.StopAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(new WriterStopObservation(true, WriterState.Stopped), new OperationWriterStore(Open()).Observe(JournalId));
        }

        public void Dispose() { _owner.Dispose(); _rootProcess?.Dispose(); }
    }
}
