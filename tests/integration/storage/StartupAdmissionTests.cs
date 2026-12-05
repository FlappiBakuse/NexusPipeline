using NexusPipeline.Platform.Maintenance;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using Xunit.Abstractions;
using static NexusPipeline.StorageTests.InitialRecoveryTests;
using NexusPipeline.Platform.Configuration;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class StartupAdmissionTests(ITestOutputHelper output)
{
    [Theory(DisplayName = "Actual Host Rejects Unrecognized Or Unrecovered Plans Before Changing The Database Set")]
    [InlineData("unknown-plan-version", false)]
    [InlineData("unknown-plan-version", true)]
    [InlineData("unbound-plan", false)]
    [InlineData("unbound-plan", true)]
    [InlineData("unknown-participant", false)]
    [InlineData("unknown-participant", true)]
    [InlineData("unsupported-kind", false)]
    [InlineData("unsupported-kind", true)]
    [InlineData("known-active", false)]
    [InlineData("known-active", true)]
    public async Task PreservesUnrecognizedPlans(string fault, bool retainRollbackJournal)
    {
        var fixture = Create(fault);
        var rollback = fixture.Database.DatabasePath + "-journal";
        if (retainRollbackJournal) PreserveRollbackJournal(fixture, rollback);
        var rollbackBytes = File.Exists(rollback) ? File.ReadAllBytes(rollback) : null;
        if (retainRollbackJournal)
        {
            Assert.NotNull(rollbackBytes);
            Assert.True(rollbackBytes.Length >= 512);
            Assert.All(rollbackBytes.Take(8), value => Assert.Equal((byte)0, value));
        }
        else Assert.True(rollbackBytes is null or { Length: 0 });
        var before = Fingerprints(fixture.Instance.RuntimeRoot);
        var target = PhysicalObjectIdentity.Read(fixture.Target);
        using var job = new OwnedWorkerJob();
        using var streams = new OwnedProcessOutput();
        var identity = Start(job, fixture, 0, streams);
        using var stderr = new StreamReader(streams.StandardError);
        var errors = stderr.ReadToEndAsync();
        var stdout = streams.StandardOutput.CopyToAsync(Stream.Null);
        using var process = Process.GetProcessById(identity.ProcessId);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await process.WaitForExitAsync(timeout.Token);
        Assert.Equal(1, process.ExitCode);
        await Stopped(job);
        var diagnostic = await errors.WaitAsync(timeout.Token);
        await stdout.WaitAsync(timeout.Token);
        File.WriteAllText(Path.Combine(fixture.Root, "host-startup.stderr.log"), diagnostic);
        var reason = fault switch
        {
            "unbound-plan" => "configuration_journal_plan_unbound",
            "known-active" => "startup_journal_writer_stop_unconfirmed",
            _ => "unsupported_or_invalid_contract"
        };
        Assert.Equal(reason, Assert.Single(ReadFailureReasons(diagnostic)));
        var after = Fingerprints(fixture.Instance.RuntimeRoot);
        Assert.Equal(before, after);
        Assert.Equal(rollbackBytes, File.Exists(rollback) ? File.ReadAllBytes(rollback) : null);
        Assert.Equal(target, PhysicalObjectIdentity.Read(fixture.Target));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(fixture.Target));
        output.WriteLine(JsonSerializer.Serialize(new { faultPoint = fault, retainRollbackJournal, rollbackBytes = rollbackBytes?.Length, identity, reason, before, after,
            nativeExitCode = process.ExitCode, accounting = job.GetAccounting(), allProcessesStopped = job.ActiveProcessIds().Count == 0 }));
    }

    [Fact(DisplayName = "A Completed Typed Configuration Plan Can Be Admitted Without Rewriting Its Original File Group")]
    public void AdmitsCompletedPlans()
    {
        var fixture = Create("known-active");
        Complete(fixture);
        var before = Fingerprints(fixture.Instance.RuntimeRoot);
        var reopened = NexusStateDatabase.OpenExisting(fixture.Instance, Path.Combine(fixture.Root, "diagnostics"),
            new JournalStartupAdmission(fixture.Instance, fixture.Contracts, null, null, null), null);
        Assert.Equal(fixture.Database.InstanceId, reopened.InstanceId);
        Assert.Equal(before, Fingerprints(fixture.Instance.RuntimeRoot));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(fixture.Root, "diagnostics")));
        AssertCompleted(fixture, reopened);
    }

    [Fact(DisplayName = "Actual Host Serves The Current Control Plane After A Typed Configuration Journal Has Completed")]
    public async Task ServesRecoveredState()
    {
        var fixture = Create("known-active");
        Complete(fixture);
        var original = PhysicalObjectIdentity.Read(fixture.Target);
        var journals = new OperationStateStore(fixture.Instance, fixture.Contracts);
        var history = journals.ReadAllRevisions(fixture.JournalId).Select(item => item.Export()).ToArray();
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        using var job = new OwnedWorkerJob();
        var identity = Start(job, fixture, port);
        using var process = Process.GetProcessById(identity.ProcessId);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = TimeSpan.FromMilliseconds(250) };
        JsonDocument? capability = null;
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(10) && !process.HasExited)
        {
            try
            {
                using var response = await http.GetAsync("control/v1/capabilities");
                response.EnsureSuccessStatusCode();
                capability = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
                break;
            }
            catch (HttpRequestException) { await Task.Delay(25); }
            catch (TaskCanceledException) { await Task.Delay(25); }
        }
        using (capability)
        {
            Assert.NotNull(capability);
            Assert.Equal(fixture.Instance.InstanceId, capability.RootElement.GetProperty("instanceId").GetGuid());
        }
        Assert.True(await job.StopAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0u, job.GetAccounting().ActiveProcesses);
        AssertCompleted(fixture, fixture.Database);
        Assert.Equal(history, journals.ReadAllRevisions(fixture.JournalId).Select(item => item.Export()));
        Assert.Equal(original, PhysicalObjectIdentity.Read(fixture.Target));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(fixture.Target));
        output.WriteLine(JsonSerializer.Serialize(new { identity, servedCurrentControlPlane = true, forcedFixtureStop = true,
            allProcessesStopped = job.ActiveProcessIds().Count == 0, scope = "Startup admission only; fixture termination is not graceful desktop shutdown evidence" }));
    }

    private static void Complete(Fixture fixture)
    {
        var session = new ConfigurationRecoverySession(fixture.Instance, fixture.JournalId, fixture.Contracts, fixture.Database,
            () => new(fixture.Instance.InstanceId, fixture.JournalId, true, WriterState.Stopped), null);
        Assert.Equal(ConfigurationRecoveryResult.NotExecuted, new ConfigurationRecovery(session).Recover(false));
    }

    [Fact(DisplayName = "Full Admission Rejects Corrupt Completed History And Startup Recovers Only Active Work")]
    public void ChecksCompletedFamilies()
    {
        var fixture = CompletedFamilies();
        var admission = new JournalStartupAdmission(fixture.Instance, fixture.Contracts, null, null, null);
        var original = Fingerprints(fixture.Instance.RuntimeRoot);
        var database = NexusStateDatabase.OpenExisting(fixture.Instance, Path.Combine(fixture.Root, "diagnostics"), admission, null);
        Assert.Equal(original, Fingerprints(fixture.Instance.RuntimeRoot));
        AssertCompleted(fixture, database);
        var journal = Path.Combine(fixture.Instance.RuntimeRoot, "journals", fixture.JournalId.ToString("D"));
        var path = Directory.GetFiles(journal).Order(StringComparer.Ordinal).Last();
        var document = JsonNode.Parse(File.ReadAllBytes(path))!; document["version"] = 999;
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(document));
        var roots = new PayloadApplyRoots(fixture.Root, Path.Combine(fixture.Instance.RuntimeRoot, "extensions"));
        var recovery = new StartupJournalRecovery(fixture.Instance, fixture.Contracts, database, roots, null);
        using (var lease = InstanceLease.Acquire(fixture.Instance, fixture.Contracts))
        {
            using (var observation = new DatabaseObservation(database))
            {
                var before = Fingerprints(fixture.Instance.RuntimeRoot, lockHeld: true);
                Assert.Equal("unsupported_or_invalid_contract", Assert.Throws<JsonException>(() =>
                    NexusStateDatabase.OpenExisting(fixture.Instance, Path.Combine(fixture.Root, "diagnostics"), admission, lease)).Message);
                Assert.Equal(before, Fingerprints(fixture.Instance.RuntimeRoot, lockHeld: true));
            }
            var history = Path.Combine(fixture.Instance.RuntimeRoot, "journals");
            var beforeRecovery = Fingerprints(history);
            Assert.Empty(new OperationRecoveryStore(database).ReadActiveSnapshot().Journals);
            Assert.True(recovery.Recover(lease).Current.IsReady);
            Assert.Equal(beforeRecovery, Fingerprints(history));
            AssertCompleted(fixture, database);
            lease.VerifyHeld(fixture.Instance);
        }
        Directory.Move(fixture.Instance.RuntimeRoot, fixture.Instance.RuntimeRoot + "-released");
    }

    [Fact(DisplayName = "Parallel Claim Inventory Rejects A Late Invalid Claim And Releases Every Protected File Without Rewriting Data")]
    public void ChecksClaimBatches()
    {
        var fixture = CompletedFamilies();
        JournalClaimInventory.VerifyInventory(fixture.Instance, fixture.Database, fixture.Contracts, null);
        fixture.Database.Write((connection, transaction) =>
        {
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "INSERT INTO main.journal_resource_claims VALUES($journal,'configuration:startup-fixture',1);";
            command.Parameters.AddWithValue("$journal", fixture.JournalId.ToString("D"));
            return command.ExecuteNonQuery();
        }, false);
        using (var connection = DatabaseConnections.Open(fixture.Database.DatabasePath, false, true))
            _ = DatabaseConnections.Scalar(connection, "PRAGMA journal_mode=DELETE;");
        var before = Fingerprints(fixture.Instance.RuntimeRoot);
        Assert.Equal("journal_resource_claims_unbound", Assert.Throws<IOException>(() =>
            JournalClaimInventory.VerifyInventory(fixture.Instance, fixture.Database, fixture.Contracts, null)).Message);
        Assert.Equal(before, Fingerprints(fixture.Instance.RuntimeRoot));
        Assert.Equal("journal_resource_claims_unbound", Assert.Throws<IOException>(() =>
            NexusStateDatabase.OpenExisting(fixture.Instance, Path.Combine(fixture.Root, "diagnostics"),
                new JournalStartupAdmission(fixture.Instance, fixture.Contracts, null, null, null), null)).Message);
        Assert.Equal(before, Fingerprints(fixture.Instance.RuntimeRoot));
        Directory.Move(fixture.Instance.RuntimeRoot, fixture.Instance.RuntimeRoot + "-released");
    }

    private static Fixture CompletedFamilies()
    {
        var families = new List<Fixture>();
        for (var index = 0; index < 10; index++)
        {
            var fixture = Create("known-active", families.LastOrDefault());
            Complete(fixture);
            families.Add(fixture);
        }
        return families.OrderBy(item => item.JournalId.ToString("D"), StringComparer.Ordinal).Last();
    }

    private static Fixture Create(string fault, Fixture? previous = null)
    {
        var root = previous?.Root ?? Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, Guid.NewGuid().ToString("N"));
        var contracts = previous?.Contracts ?? new ContractReader();
        var instance = previous?.Instance ?? new InstanceRoot(contracts).OpenOrCreate(Path.Combine(root, "runtime"));
        using var lease = InstanceLease.Acquire(instance, contracts);
        var database = previous?.Database ?? NexusStateDatabase.CreateFresh(instance, null);
        var target = Path.Combine(root, "target.config");
        File.WriteAllBytes(target, [1, 2, 3]);
        var candidate = Path.Combine(root, "candidate.config");
        File.WriteAllBytes(candidate, [4, 5]);
        var blobs = new RuntimePayloadStore(instance, contracts);
        var archive = new RuntimeTreeTransfer(new(SnapshotBudget.Default), blobs);
        var operation = new OperationIdentity(Guid.NewGuid(), "fixture", new string('a', 64), "configuration.exchange");
        var plan = new FrozenConfigurationExchange(instance.InstanceId, operation.OperationId, Guid.NewGuid(), JournalKind.ConfigExchange,
            target, PhysicalObjectIdentity.Read(root), archive.Capture(target, default), archive.Capture(candidate, default));
        using var preparedPlan = new ConfigurationPlanCodec(instance, blobs).Freeze(plan);
        var reference = preparedPlan.Reference;
        if (fault is "unknown-plan-version" or "unbound-plan")
        {
            var changed = JsonNode.Parse(File.ReadAllBytes(Path.Combine(instance.RuntimeRoot, reference.RelativePath)))!;
            if (fault == "unknown-plan-version") changed["version"] = 17;
            else changed["operationId"] = Guid.NewGuid().ToString("D");
            reference = blobs.PersistPlan(JsonSerializer.SerializeToUtf8Bytes(changed));
        }
        var kind = fault == "unsupported-kind" ? JournalKind.FileCleanup : plan.Kind;
        var registered = new RegisteredJournal(plan.JournalId, operation.OperationId, kind, JournalPhase.Prepared, 1,
            reference.RelativePath, reference.Sha256, ["configuration:startup-fixture"]);
        var effect = new FileEffect(plan.JournalId, kind == JournalKind.FileCleanup ? "remove-owned" : "install-candidate",
            kind == JournalKind.FileCleanup ? FileEffectAction.RemoveOwned : FileEffectAction.InstallCandidate, FileEffectState.Pending, reference.Sha256, null);
        new OperationRecoveryStore(database).AcceptPrepared(operation, registered, [effect], DateTimeOffset.UtcNow, null);
        WriteJournal(instance, contracts, registered, fault);
        return new(root, instance, contracts, database, target, registered);
    }

    private static void PreserveRollbackJournal(Fixture fixture, string path)
    {
        byte[] retained;
        using (var connection = NexusPipeline.TestFixtures.DatabaseFixtureConnection.Open($"Data Source={fixture.Database.DatabasePath};Pooling=False"))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA main.journal_mode=PERSIST;";
            Assert.Equal("persist", command.ExecuteScalar());
            command.CommandText = "PRAGMA main.journal_size_limit=-1;";
            Assert.Equal(-1L, command.ExecuteScalar());
            command.Parameters.AddWithValue("$id", fixture.Registered.OperationId.ToString("D"));
            command.CommandText = "SELECT request_digest FROM main.operations WHERE operation_id=$id;";
            var original = Assert.IsType<string>(command.ExecuteScalar());
            command.CommandText = "UPDATE main.operations SET request_digest=$digest WHERE operation_id=$id;";
            var changed = new string('b', 64);
            Assert.NotEqual(original, changed);
            var digest = command.Parameters.AddWithValue("$digest", changed);
            Assert.Equal(1, command.ExecuteNonQuery());
            digest.Value = original;
            Assert.Equal(1, command.ExecuteNonQuery());
            retained = Quiescent(path);
            Assert.True(retained.Length >= 512, "SQLite must leave the committed rollback journal before the connection closes.");
        }
        File.WriteAllBytes(path, retained);
    }

    private static void WriteJournal(RuntimeInstance instance, ContractReader contracts, RegisteredJournal journal, string fault)
    {
        var document = new JsonObject
        {
            ["format"] = "nexus.execution.journal", ["version"] = 1, ["instanceId"] = instance.InstanceId,
            ["journalId"] = journal.JournalId, ["operationId"] = journal.OperationId,
            ["operationKind"] = journal.Kind == JournalKind.FileCleanup ? "fileCleanup" : "configExchange",
            ["phase"] = "prepared", ["revision"] = 1, ["updatedAt"] = "2026-10-19T00:00:00Z", ["planPath"] = journal.PlanPath,
            ["planDigest"] = journal.PlanDigest, ["resourceKeys"] = new JsonArray("configuration:startup-fixture"),
            ["participants"] = new JsonArray(), ["receipts"] = new JsonArray()
        };
        if (fault == "unknown-participant") document["participants"] = new JsonArray(new JsonObject
        {
            ["participantId"] = Guid.NewGuid(), ["kind"] = "directory", ["resourceKey"] = "configuration:startup-fixture",
            ["identity"] = new JsonObject { ["format"] = "nexus.configuration.workspace", ["version"] = 17 }
        });
        new OperationStateStore(instance, contracts).Create(JsonSerializer.SerializeToUtf8Bytes(document));
    }

    private static OwnedWorkerIdentity Start(OwnedWorkerJob job, Fixture fixture, int port, OwnedProcessOutput? streams = null) => job.Start(
        Environment.GetEnvironmentVariable("NEXUS_TEST_HOST_EXE")!, ["serve", "--runtime-root", fixture.Instance.RuntimeRoot, "--port", port.ToString()],
        fixture.Root, fixture.Instance.InstanceId, Guid.NewGuid(), identity =>
            File.WriteAllBytes(Path.Combine(fixture.Root, "host-launch.json"), JsonSerializer.SerializeToUtf8Bytes(identity)), streams);

    private static IEnumerable<string?> ReadFailureReasons(string diagnostic)
    {
        foreach (var line in diagnostic.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.StartsWith('{')) continue;
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.TryGetProperty("kind", out var kind) && kind.GetString() == "host.startup.failed")
                yield return root.GetProperty("reason").GetString();
        }
    }

    private static void AssertCompleted(Fixture fixture, NexusStateDatabase database)
    {
        var registry = new OperationRecoveryStore(database);
        var journal = AssertRegistration(registry, fixture.Registered, JournalPhase.Committed);
        Assert.DoesNotContain(registry.ReadSnapshot().Isolations, item => item.JournalId == journal.JournalId);
        var effect = Assert.Single(new FileEffectOutbox(database).Read(journal.JournalId));
        Assert.Equal(FileEffectAction.InstallCandidate, effect.Action);
        Assert.Equal(FileEffectState.NotExecuted, effect.State);
        Assert.Equal(journal.PlanDigest, effect.IntentDigest);
        Assert.NotNull(effect.ReceiptDigest);
    }

    private static async Task Stopped(OwnedWorkerJob job)
    {
        for (var count = 0; count < 250 && job.GetAccounting().ActiveProcesses != 0; count++) await Task.Delay(20);
        Assert.Equal(0u, job.GetAccounting().ActiveProcesses);
        Assert.Empty(job.ActiveProcessIds());
    }

    private static byte[] Quiescent(string path)
    {
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[checked((int)source.Length)];
        source.ReadExactly(bytes);
        return bytes;
    }

    private static string[] Fingerprints(string root, bool lockHeld = false) => Directory.GetFiles(root, "*", SearchOption.AllDirectories)
        .Where(path => !Path.GetRelativePath(root, path).StartsWith("diagnostics" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        .Where(path => !lockHeld || !StringComparer.OrdinalIgnoreCase.Equals(path, Path.Combine(root, "instance.lock")))
        .Order(StringComparer.Ordinal).Select(path => Path.GetRelativePath(root, path) + ":" +
            Convert.ToHexStringLower(SHA256.HashData(lockHeld ? Quiescent(path) : File.ReadAllBytes(path)))).ToArray();

    private sealed record Fixture(string Root, RuntimeInstance Instance, ContractReader Contracts, NexusStateDatabase Database, string Target, RegisteredJournal Registered)
    {
        internal Guid JournalId => Registered.JournalId;
    }
}
