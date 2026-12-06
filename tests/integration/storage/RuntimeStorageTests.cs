using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Control;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Host.Control.Mcp;
using NexusPipeline.Host.Control.Records;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Core.Records;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Security;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class RuntimeStorageTests
{
    [Fact]
    public async Task StartupCollectsOnlyVerifiedUnreferencedSecretCandidates()
    {
        var root = OwnedRoot();
        await WithHost(root, _ => Task.CompletedTask);
        var instance = new InstanceRoot(new()).OpenExisting(root);
        string orphanPath;
        string livePath;
        string unknownPath;
        using (var lease = InstanceLease.Acquire(instance, new()))
        {
            var database = NexusStateDatabase.OpenCurrent(instance, lease);
            var key = new NexusPipeline.Core.Secrets.SecretFieldKey("fixture-extension", Guid.NewGuid(), "token");
            using var secret = new NexusPipeline.Core.Secrets.SecretValue("startup-cleanup-fixture");
            var store = new SecretFieldStore(instance, database, null);
            var committed = await store.ApplyAsync(Guid.NewGuid(), key, 0, NexusPipeline.Core.Secrets.SecretDisposition.Set, secret, default);
            var files = new NexusPipeline.Platform.Security.SecretPayloadFiles(instance, new());
            using (var orphan = files.WriteCandidate(key, secret)) orphanPath = files.PathFor(orphan.Identity);
            livePath = Directory.GetFiles(Path.GetDirectoryName(orphanPath)!, $"{committed.SecretId:D}-*.dpapi").Single();
            unknownPath = Path.Combine(Path.GetDirectoryName(orphanPath)!, $"{Guid.NewGuid():D}-{new string('0', 64)}.dpapi");
            File.WriteAllBytes(unknownPath, [1, 2, 3]);
        }
        await WithHost(root, _ =>
        {
            Assert.False(File.Exists(orphanPath));
            Assert.True(File.Exists(livePath));
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(unknownPath));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ColdStartsAndRepairsThroughTheHost()
    {
        var root = OwnedRoot();
        await WithHost(root, async address =>
        {
            using var client = new HttpClient();
            using var response = await client.GetAsync(new Uri(address, "/control/v1/status"));
            response.EnsureSuccessStatusCode();
        });
        var instance = new InstanceRoot(new()).OpenExisting(root);
        var layout = new RuntimeLayout(instance);
        using (var identity = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "instance.json"))))
            Assert.Equal(RuntimeLayout.DataFormatVersion, identity.RootElement.GetProperty("dataFormatVersion").GetInt32());
        Assert.Equal(RuntimeConfigStore.Names.Order(), Directory.GetFiles(layout.Config, "*.json")
            .Select(Path.GetFileName).Where(name => !name!.StartsWith('.')).Order());
        Assert.True(File.Exists(layout.Database));
        Assert.False(Directory.Exists(Path.Combine(root, "domain-state")));
        Assert.False(Directory.Exists(Path.Combine(root, "journals")));
        Assert.False(Directory.Exists(Path.Combine(root, "blobs")));
        Assert.All(Directory.EnumerateFileSystemEntries(layout.State), path =>
            Assert.Contains(Path.GetFileName(path), new[] { "nexus.db", "nexus.db-wal", "nexus.db-shm" }));
        using (var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true))
            Assert.Equal("wal", DatabaseConnections.Scalar(connection, "PRAGMA journal_mode;"));
        foreach (var name in new[] { "judgements", "profiles", "logs/host", "logs/runs", "screenshots", "plugins", "backups" })
            Assert.True(Directory.Exists(Path.Combine(layout.Data, name)));

        var ordinary = Path.Combine(layout.Config, "accounts.json");
        var settings = Path.Combine(layout.Config, "settings.json");
        File.WriteAllBytes(settings, RuntimeDocumentFile.Encode(HostSettings.Default with
            { Service = HostSettings.Default.Service with { AllowRemoteAccess = true } }));
        await WithHost(root, async ready =>
        {
            Assert.Equal(IPAddress.Any, Assert.Single(IPGlobalListeners(ready.Port)).Address);
            using var client = new HttpClient { BaseAddress = ready };
            var notifications = Path.Combine(layout.Config, "notifications.json");
            var original = File.ReadAllBytes(notifications);
            File.WriteAllText(notifications, "[");
            using (var invalidStatus = JsonDocument.Parse(await client.GetStringAsync("/control/v1/status")))
            {
                var storage = invalidStatus.RootElement.GetProperty("storage");
                Assert.False(storage.GetProperty("automaticNotifications").GetBoolean());
                Assert.True(storage.GetProperty("automaticScheduling").GetBoolean());
                Assert.Contains(storage.GetProperty("diagnostics").EnumerateArray(), item =>
                    item.GetProperty("fileName").GetString() == "notifications.json");
            }
            File.WriteAllBytes(notifications, original);
            using var repaired = JsonDocument.Parse(await client.GetStringAsync("/control/v1/status"));
            Assert.True(repaired.RootElement.GetProperty("storage").GetProperty("automaticNotifications").GetBoolean());
        });
        byte[] invalid = "[\n  ,\n]\n"u8.ToArray();
        File.WriteAllBytes(ordinary, invalid);
        File.WriteAllBytes(settings, invalid);
        await WithHost(root, async ready =>
        {
            var endpoint = Assert.Single(IPGlobalListeners(ready.Port));
            Assert.Equal(IPAddress.Loopback, endpoint.Address);
            using var client = new HttpClient { BaseAddress = ready };
            using var status = JsonDocument.Parse(await client.GetStringAsync("/control/v1/status"));
            var store = status.RootElement.GetProperty("storage");
            Assert.Equal("repair", store.GetProperty("mode").GetString());
            Assert.False(store.GetProperty("automaticScheduling").GetBoolean());
            Assert.False(store.GetProperty("automaticNotifications").GetBoolean());
            foreach (var name in new[] { "accounts.json", "settings.json" })
                Assert.Contains(store.GetProperty("diagnostics").EnumerateArray(), item =>
                    item.GetProperty("fileName").GetString() == name && item.GetProperty("line").GetInt64() == 2);
            Assert.True((await client.GetAsync("/control/v1/doctor")).IsSuccessStatusCode);
            Assert.True((await client.GetAsync("/control/v1/runtime/storage")).IsSuccessStatusCode);
            Assert.Equal(invalid, File.ReadAllBytes(ordinary));
            Assert.Equal(invalid, File.ReadAllBytes(settings));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecoversCapturedConfigFilesAccordingToSqliteCommit(bool committed)
    {
        var instance = new InstanceRoot(new()).OpenOrCreate(OwnedRoot());
        using var lease = InstanceLease.Acquire(instance, new());
        _ = RuntimeStorage.Initialize(instance, lease);
        using var config = new RuntimeConfigStore(instance, false, null);
        var directory = new RuntimeLayout(instance).Config;
        var root = new NexusPipeline.Core.Automation.AutomationRoot(Guid.NewGuid(), 1, "New root",
            NexusPipeline.Core.Automation.AutomationRootKind.Script, OwnedRoot());
        var changes = new Dictionary<string, byte[]?>
        {
            ["roots.json"] = RuntimeDocumentFile.Encode(new[] { root }),
            ["scripts.json"] = "[ ]\n"u8.ToArray()
        };
        var originals = changes.Keys.ToDictionary(name => name, name => File.ReadAllBytes(Path.Combine(directory, name)));
        var marker = Path.Combine(directory, RuntimeConfigStore.PendingFile);
        var publication = Guid.NewGuid();
        using (var connection = DatabaseConnections.Open(DatabaseLayout.RuntimePath(instance), readOnly: false, allowPooling: false))
        using (var transaction = connection.BeginTransaction())
        {
            using var command = DatabaseConnections.Command(connection, transaction,
                "INSERT INTO main.config_publication VALUES(1,$0) ON CONFLICT(singleton) DO UPDATE SET publication_id=excluded.publication_id;",
                publication.ToString("D"));
            command.ExecuteNonQuery();
            Assert.Throws<OperationCanceledException>(() => config.Save(config.Read(true).Revision, changes, false, publication, () =>
            {
                Assert.True(File.Exists(marker));
                foreach (var (name, bytes) in changes)
                {
                    var path = Path.Combine(directory, name);
                    Assert.False(File.Exists(path));
                    Assert.Equal(bytes, File.ReadAllBytes(path + ".tmp"));
                }
                if (committed) transaction.Commit();
                throw new OperationCanceledException("config publication interrupted");
            }, false));
        }
        using var reopened = new RuntimeConfigStore(instance, false, null);
        Assert.Empty(reopened.Read(true).Diagnostics);
        foreach (var (name, bytes) in changes)
            Assert.Equal(committed ? bytes : originals[name], File.ReadAllBytes(Path.Combine(directory, name)));
        Assert.False(File.Exists(marker));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        Assert.Empty(Directory.GetFiles(directory, "*.before"));
    }

    [Fact]
    public void CompletesConfigCommitAndDetectsSameTimestampEdits()
    {
        Assert.Equal(0xef46db3751d8e999UL, ConfigFingerprint.Hash([]));
        Assert.Equal(0x44bc2cf5ad770999UL, ConfigFingerprint.Hash("abc"u8));
        var instance = new InstanceRoot(new()).OpenOrCreate(OwnedRoot());
        using var lease = InstanceLease.Acquire(instance, new());
        _ = RuntimeStorage.Initialize(instance, lease);
        using var config = new RuntimeConfigStore(instance, true, null);
        var path = new RuntimeLayout(instance).Config;
        var roots = Path.Combine(path, "roots.json");
        var prior = config.Read(true);
        var id = Guid.NewGuid();
        var root = new NexusPipeline.Core.Automation.AutomationRoot(id, 1, "A", NexusPipeline.Core.Automation.AutomationRootKind.Script, OwnedRoot());
        _ = config.Save(prior.Revision, new Dictionary<string, JsonElement>
            { ["roots.json"] = JsonSerializer.SerializeToElement(new[] { root }, RuntimeDocumentFile.Json) }, false);
        var before = config.Read(true);
        var original = File.ReadAllBytes(roots);
        var time = File.GetLastWriteTimeUtc(roots);
        var changed = original.ToArray();
        changed[Array.IndexOf(changed, (byte)'A')] = (byte)'B';
        File.WriteAllBytes(roots, changed);
        File.SetLastWriteTimeUtc(roots, time);
        Assert.Equal(time, File.GetLastWriteTimeUtc(roots));
        Assert.True(SpinWait.SpinUntil(() => config.Read(refresh: false).Revision != before.Revision, TimeSpan.FromSeconds(5)));
        using var empty = JsonDocument.Parse("[]");
        Assert.Throws<RuntimeConfigConflictException>(() => config.Save(before.Revision,
            new Dictionary<string, JsonElement> { ["roots.json"] = empty.RootElement }, false));

        var scripts = Path.Combine(path, "scripts.json");
        var nextRoots = RuntimeDocumentFile.Encode(new[] { root with { Name = "C" } });
        var script = new NexusPipeline.Core.Automation.AutomationScript(Guid.NewGuid(), 1, "Script",
            NexusPipeline.Core.Automation.AutomationKind.Generic, id, null, new(id, "fixture.exe"), [], [], [],
            new(1, 0, 0), new(NexusPipeline.Core.Automation.AutomationJudgementLanguage.Keywords, [], [], null));
        var nextScripts = RuntimeDocumentFile.Encode(new[] { NexusPipeline.Platform.Automation.AutomationConfigStore.ScriptDocument.From(script, null) });
        var originalScripts = File.ReadAllBytes(scripts);
        var originalRootsIdentity = PhysicalObjectIdentity.Read(roots);
        var originalScriptsIdentity = PhysicalObjectIdentity.Read(scripts);
        var publication = Guid.NewGuid();
        File.Move(scripts, $"{scripts}.{publication:N}.before");
        File.WriteAllBytes(roots, nextRoots);
        File.WriteAllBytes(scripts + ".tmp", nextScripts);
        var marker = Path.Combine(path, RuntimeConfigStore.PendingFile);
        File.WriteAllBytes(marker, RuntimeDocumentFile.Encode(new
        {
            revision = publication,
            ready = true,
            targets = new[]
            {
                new { fileName = "roots.json", before = ConfigFingerprint.Hash(changed), after = ConfigFingerprint.Hash(nextRoots), identity = originalRootsIdentity },
                new { fileName = "scripts.json", before = ConfigFingerprint.Hash(originalScripts), after = ConfigFingerprint.Hash(nextScripts), identity = originalScriptsIdentity }
            }
        }));
        using var reopened = new RuntimeConfigStore(instance, true, null);
        var recovered = reopened.Read(true);
        Assert.Empty(recovered.Diagnostics);
        Assert.Equal(nextScripts, File.ReadAllBytes(scripts));
        Assert.False(File.Exists(marker));
        Assert.Throws<RuntimeConfigValidationException>(() => reopened.Save(recovered.Revision,
            new Dictionary<string, JsonElement> { ["roots.json"] = empty.RootElement }, false));
        _ = reopened.Save(recovered.Revision, new Dictionary<string, JsonElement>
            { ["roots.json"] = empty.RootElement, ["scripts.json"] = empty.RootElement }, false);
        Assert.Empty(Directory.GetFiles(path, "*.tmp"));
        var bytes = File.ReadAllBytes(roots);
        Assert.Equal("[]\n"u8.ToArray(), bytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoversDatabaseAndRequiresExplicitConfirmation(bool corrupt)
    {
        var root = OwnedRoot();
        await WithHost(root, static _ => Task.CompletedTask);
        var instance = new InstanceRoot(new()).OpenExisting(root);
        var layout = new RuntimeLayout(instance);
        var savedFile = Path.Combine(layout.Data, "profiles", "keep.txt");
        var savedSecret = Path.Combine(root, "secrets", "keep.dpapi");
        byte[] asset = [21, 32, 43], secret = [11, 12, 13], broken = [68, 66, 33], wal = [14, 15], shm = [16, 17];
        File.WriteAllBytes(savedFile, asset);
        File.WriteAllBytes(savedSecret, secret);
        var identity = File.ReadAllBytes(Path.Combine(root, "instance.json"));
        var run = Guid.NewGuid();
        var binding = Guid.NewGuid();
        var account = Guid.NewGuid();
        var script = Guid.NewGuid();
        var today = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.Local).Date;
        var start = new DateTimeOffset(today.AddMinutes(-1), TimeZoneInfo.Local.GetUtcOffset(today.AddMinutes(-1)));
        var end = start.AddMinutes(2).ToUniversalTime();
        var facts = new AttemptFacts(run, Guid.NewGuid(), 1, EngineOutcome.Succeeded, BusinessOutcome.Succeeded,
            LifecycleOutcome.Completed, RecoveryOutcome.NotRequired, "execution_completed");
        var report = new ExecutionRunView(Guid.NewGuid(), run, facts.AttemptId, 1, "committed", false,
            [new("step-1", script.ToString("D"), account.ToString("D"), binding.ToString("D"), [], "collected", [])
                { Business = "Succeeded", Engine = "Succeeded" }]);
        var record = new CompletedRunRecord(script, account, end, 120000, facts, global::NexusPipeline.Core.Records.RecordDurationKind.Measured, global::NexusPipeline.Core.Records.EndTimeKind.MeasuredTerminal);
        const string logText = "archived octets";
        var logKey = new RunLogKey(run, facts.AttemptId, "step-1", global::NexusPipeline.Core.Records.RunLogRole.Main);
        var logBinding = new StepEvidenceBinding(instance.InstanceId, Guid.NewGuid(), report.OperationId, run, facts.AttemptId,
            "step-1", "Local\\NexusWorker-" + Guid.NewGuid().ToString("N"), Guid.NewGuid(), 0, new string('a', 64));
        var location = RunFileLocation.Create(instance, run, start, "Daily: run");
        RawOutputReference output;
        using (var writer = new RawOutputRecorder(instance, Path.Combine(location.Directory, "a01_01_account_script_main.log"), logBinding, null, false, 67108864L, null, null, null, false))
        {
            Assert.True(writer.TryWrite(ProcessOutputSource.StandardOutput, System.Text.Encoding.UTF8.GetBytes(logText)));
            writer.Complete(ProcessOutputSource.StandardOutput, true);
            writer.Complete(ProcessOutputSource.StandardError, true);
            output = await writer.Completion;
        }
        var summaryPath = RunSummaryArchive.Publish(instance, new(RunSummaryArchive.Format, 1, instance.InstanceId, "Daily: run", start,
            DateOnly.FromDateTime(today), record, [new(facts, report, []) { Logs = [new(logKey, 1, logBinding, output)] }],
            [new(binding, start.AddMinutes(1).UtcTicks)]));
        File.Delete(layout.Database);
        if (corrupt) File.WriteAllBytes(layout.Database, broken);
        File.WriteAllBytes(layout.Database + "-wal", wal);
        File.WriteAllBytes(layout.Database + "-shm", shm);
        await WithHost(root, async address =>
        {
            using var client = new HttpClient { BaseAddress = address };
            using var status = JsonDocument.Parse(await client.GetStringAsync("/control/v1/status"));
            var store = status.RootElement.GetProperty("storage");
            Assert.Equal("recovery", store.GetProperty("mode").GetString());
            Assert.False(store.GetProperty("automaticScheduling").GetBoolean());
            Assert.False(store.GetProperty("automaticNotifications").GetBoolean());
            var archived = Path.Combine(layout.State, store.GetProperty("database").GetProperty("preservedDatabase").GetString()!);
            if (corrupt) Assert.Equal(broken, File.ReadAllBytes(archived));
            Assert.Equal(wal, File.ReadAllBytes(archived + "-wal"));
            Assert.Equal(shm, File.ReadAllBytes(archived + "-shm"));
            Assert.Equal(asset, File.ReadAllBytes(savedFile));
            Assert.Equal(secret, File.ReadAllBytes(savedSecret));
            Assert.Equal(identity, File.ReadAllBytes(Path.Combine(root, "instance.json")));
            using (var index = NexusStateDatabase.OpenCurrent(instance, readOnly: true))
            using (var query = index.CreateCommand())
            {
                query.CommandText = "SELECT relative_path FROM history_runs WHERE run_id=$run AND outcome='Succeeded';";
                query.Parameters.AddWithValue("$run", run.ToString("D"));
                Assert.Equal(summaryPath, query.ExecuteScalar());
                query.CommandText = "SELECT account_id FROM history_steps WHERE run_id=$run AND attempt=1 AND step=1;";
                Assert.Equal(account.ToString("D"), query.ExecuteScalar());
                query.CommandText = "SELECT tone FROM binding_latest_results WHERE run_id=$run;";
                Assert.Equal("ok", query.ExecuteScalar());
                query.CommandText = "SELECT started_at_utc_ticks FROM binding_history_successes WHERE run_id=$run;";
                Assert.Equal(start.AddMinutes(1).UtcTicks, query.ExecuteScalar());
                query.CommandText = "SELECT business_outcome FROM script_run_records WHERE run_id=$run AND script_id=$script;";
                query.Parameters.AddWithValue("$script", script.ToString("D"));
                Assert.Equal((long)BusinessOutcome.Succeeded, query.ExecuteScalar());
            }
            Assert.StartsWith("data/logs/runs/" + start.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), summaryPath);
            using (var restored = JsonDocument.Parse(await client.GetStringAsync($"/control/v1/records/{run:D}/attempts/{facts.AttemptId:D}/report")))
                Assert.Equal(facts.AttemptId, restored.RootElement.GetProperty("attemptId").GetGuid());
            using (var restoredList = JsonDocument.Parse(await client.GetStringAsync("/control/v1/records")))
                Assert.Equal(run, Assert.Single(restoredList.RootElement.GetProperty("items").EnumerateArray())
                    .GetProperty("finalAttempt").GetProperty("runId").GetGuid());
            using (var restoredRecord = JsonDocument.Parse(await client.GetStringAsync($"/control/v1/records/{run:D}")))
                Assert.Equal(run, restoredRecord.RootElement.GetProperty("finalAttempt").GetProperty("runId").GetGuid());
            using (var chart = JsonDocument.Parse(await client.GetStringAsync($"/control/v1/records/summary/scripts/days?scriptIds={script:D}")))
            {
                var item = Assert.Single(chart.RootElement.GetProperty("items").EnumerateArray());
                Assert.Equal(script, item.GetProperty("scriptId").GetGuid());
                Assert.Equal(1, item.GetProperty("succeeded").EnumerateArray().Sum(point => point.GetInt64()));
            }
            var tailPath = $"/control/v1/records/{run:D}/attempts/{facts.AttemptId:D}/logs/step-1/main/tail?maximumBytes=6";
            using var httpTail = JsonDocument.Parse(await client.GetStringAsync(tailPath));
            AssertTail(httpTail.RootElement, "octets");
            var cliStart = new ProcessStartInfo(Environment.GetEnvironmentVariable("NEXUS_TEST_HOST_EXE")!)
            { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
            foreach (var argument in new[] { "control", "record-log-tail", "--address", address.AbsoluteUri, "--run-id",
                run.ToString("D"), "--attempt-id", facts.AttemptId.ToString("D"), "--step-id", "step-1", "--role", "main", "--maximum-bytes", "6" })
                cliStart.ArgumentList.Add(argument);
            using var cli = Process.Start(cliStart) ?? throw new IOException("fixture_host_missing");
            var cliOutput = cli.StandardOutput.ReadToEndAsync();
            try
            {
                await cli.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                Assert.Equal(0, cli.ExitCode);
                using var cliTail = JsonDocument.Parse(await cliOutput);
                AssertTail(cliTail.RootElement.GetProperty("body"), "octets");
            }
            finally { if (!cli.HasExited) cli.Kill(entireProcessTree: true); }
            Assert.True((await client.GetAsync("/control/v1/doctor")).IsSuccessStatusCode);
            Assert.True((await client.GetAsync("/control/v1/runtime/storage")).IsSuccessStatusCode);
            using var body = new StringContent("{\"confirm\":true}", System.Text.Encoding.UTF8, "application/json");
            using var response = await client.PostAsync("/control/v1/runtime/storage/confirm-recovery", body);
            response.EnsureSuccessStatusCode();
        });
        using var lease = InstanceLease.Acquire(instance, new());
        var database = NexusStateDatabase.OpenOrCreate(instance, lease);
        Assert.False(database.Recovery.RequiresConfirmation);
        var runtime = NexusStateDatabase.OpenCurrent(instance, lease);
        Assert.Equal(1, ExecutionBindingSuccesses.Today(runtime, end)[binding]);
        var useCases = new RecordUseCases(new RunRecordStore(runtime), new AttemptHistoryReader(runtime, instance),
            new LogCatalogReader(instance, runtime), new ExecutionLogReader(instance, runtime, new()), new ImageCatalogReader(instance, runtime), null!);
        var mcp = new McpRecordTools(useCases, null!);
        var auth = new AuthenticatedControlRequest(ControlOrigin.Mcp, "archive-read-fixture", null, () => new(true, false));
        var reply = JsonSerializer.SerializeToElement(mcp.Call(auth, JsonSerializer.SerializeToElement(new
        { name = "record_log_tail", arguments = new { runId = run, attemptId = facts.AttemptId, stepId = "step-1", role = "main", maximumBytes = 6 } })),
            JsonSerializerOptions.Web);
        AssertTail(reply.GetProperty("structuredContent"), "octets");
        using var connection = database.Open();
        Assert.Equal("wal", Scalar(connection, "journal_mode"));
        Assert.Equal(1L, Scalar(connection, "synchronous"));
        Assert.Equal(2L, Scalar(connection, "temp_store"));
        Assert.Equal(5000L, Scalar(connection, "busy_timeout"));
        Assert.Equal(1L, Scalar(connection, "foreign_keys"));
        Assert.Equal(2L, database.Write((committing, transaction) =>
        {
            using var command = committing.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "PRAGMA synchronous;";
            return command.ExecuteScalar();
        }, durable: true));
        Assert.False(database.CheckpointPassive().Busy);
        var backup = Path.Combine(layout.State, "backup.db");
        database.BackupTo(backup);
        using var copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backup, Pooling = false }.ToString());
        copy.Open();
        Assert.Equal("ok", Scalar(copy, "integrity_check"));
    }

    private static void AssertTail(JsonElement response, string expected)
    {
        Assert.True(response.GetProperty("prefixOmitted").GetBoolean());
        var slice = Assert.Single(response.GetProperty("slices").EnumerateArray());
        Assert.Equal(expected, System.Text.Encoding.UTF8.GetString(slice.GetProperty("bytes").GetBytesFromBase64()));
    }

    private static object? Scalar(SqliteConnection connection, string pragma)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA " + pragma + ";";
        return command.ExecuteScalar();
    }

    private static System.Net.IPEndPoint[] IPGlobalListeners(int port) => System.Net.NetworkInformation.IPGlobalProperties
        .GetIPGlobalProperties().GetActiveTcpListeners().Where(item => item.Port == port).ToArray();

    private static string OwnedRoot() => Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!,
        "runtime-storage-" + Guid.NewGuid().ToString("N"), "runtime");

    internal static async Task WithHost(string root, Func<Uri, Task> test)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("NEXUS_TEST_HOST_EXE")!)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var value in new[] { "serve", "--runtime-root", root, "--port", "0" }) start.ArgumentList.Add(value);
        using var host = Process.Start(start) ?? throw new IOException("fixture_host_missing");
        var errors = ReadDiagnosticTailAsync(host.StandardError);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            while (await host.StandardOutput.ReadLineAsync(limit.Token) is { } line)
            {
                if (!line.StartsWith('{')) continue;
                using var frame = JsonDocument.Parse(line);
                if (!frame.RootElement.TryGetProperty("kind", out var kind) || kind.GetString() != "host.ready") continue;
                await test(new Uri(frame.RootElement.GetProperty("address").GetString()!));
                return;
            }
            throw new IOException("fixture_host_not_ready: " + await errors.WaitAsync(limit.Token));
        }
        finally
        {
            if (!host.HasExited) host.Kill(entireProcessTree: true);
            await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await errors.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static async Task<string> ReadDiagnosticTailAsync(StreamReader reader)
    {
        const int capacity = 4096;
        var tail = new char[capacity];
        var chunk = new char[capacity];
        var length = 0;
        while (await reader.ReadAsync(chunk.AsMemory()) is var count && count > 0)
        {
            var keep = Math.Min(length, capacity - count);
            tail.AsSpan(length - keep, keep).CopyTo(tail);
            chunk.AsSpan(0, count).CopyTo(tail.AsSpan(keep));
            length = keep + count;
        }
        return new(tail, 0, length);
    }
}
