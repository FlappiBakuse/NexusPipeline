using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Journals;
using Xunit;

namespace NexusPipeline.StorageTests;

public sealed class JournalStoreTests
{
    [Fact(DisplayName = "An Incompatible Publication Mutex Reports Its Windows Owner And DACL")]
    [SupportedOSPlatform("windows")]
    public void ReportsPublicationMutexAccess()
    {
        var fixture = NewFixture("configExchange");
        var name = JournalPublicationGate.Name(fixture.Instance, fixture.Id);
        var security = new MutexSecurity();
        using var identity = WindowsIdentity.GetCurrent();
        security.SetOwner(identity.User!);
        security.AddAccessRule(new MutexAccessRule(identity.User!, MutexRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            MutexRights.Synchronize, AccessControlType.Allow));
        using var incompatible = MutexAcl.Create(false, $@"Global\{name}", out var created, security);
        Assert.True(created);

        var error = Assert.Throws<IOException>(() => JournalPublicationGate.Acquire(fixture.Instance, fixture.Id).Dispose());
        Assert.StartsWith("journal_publication_mutex_access", error.Message);
        Assert.Contains("O:", error.Message);
        Assert.Contains("D:", error.Message);
    }

    [Theory(DisplayName = "Every Kind Keeps Its Legal Append Only History Across New Store Instances")]
    [InlineData("configExchange")]
    [InlineData("configEdit")]
    [InlineData("fileCleanup")]
    [InlineData("runAttempt")]
    [InlineData("updateApply")]
    [InlineData("extensionApply")]
    public void KeepsAppendHistory(string kind)
    {
        var fixture = NewFixture(kind);
        var borrowedBytes = Bytes(fixture.Document); var borrowedExpected = borrowedBytes.ToArray();
        var borrowed = JournalDocument.ReadBorrowed(borrowedBytes, new());
        Array.Fill(borrowedBytes, (byte)'x');
        Assert.Throws<JsonException>(() => JournalDocument.ReadBorrowed(borrowedBytes, new()));
        Assert.Equal(borrowedExpected, borrowed.Export());
        var history = new List<byte[]> { Bytes(fixture.Document) };
        fixture.Store.Create(history[0]);
        var phases = kind is "configExchange" or "configEdit"
            ? new[] { "applying", "applied", "reverting", "reverted", "committed" }
            : ["applying", "applied", "committed"];
        foreach (var phase in phases)
        {
            Advance(fixture.Document, phase);
            var revision = Bytes(fixture.Document);
            fixture.Store.Append(fixture.Id, fixture.Document["revision"]!.GetValue<long>() - 1, revision);
            history.Add(revision);
        }
        var reopened = new JournalStore(fixture.Instance, new ContractReader()).Read(fixture.Id);
        Assert.Equal(JournalPhase.Committed, reopened.Phase);
        Assert.Equal(phases.Length + 1, reopened.Revision);
        Assert.Equal(history.ToArray(), new JournalStore(fixture.Instance, new()).ReadAllRevisions(fixture.Id)
            .Select(revision => revision.Export()).ToArray());
        var previous = Directory.GetFiles(fixture.Directory).Select(File.ReadAllBytes).ToArray();
        Advance(fixture.Document, "quarantined");
        Assert.Throws<IOException>(() => fixture.Store.Append(fixture.Id, reopened.Revision, Bytes(fixture.Document)));
        Assert.Equal(previous, Directory.GetFiles(fixture.Directory).Select(File.ReadAllBytes).ToArray());
    }

    [Fact(DisplayName = "Escaped Journal Elements Keep Owned Bytes After The Original Text Memo Evicts Them")]
    public void RetainsElementsAfterEviction()
    {
        var fixture = NewFixture();
        var contracts = new ContractReader();
        var original = Bytes(fixture.Document);
        var borrowed = original.ToArray();
        var document = JournalDocument.ReadBorrowed(borrowed, contracts);
        var plan = document.Root.GetProperty("planPath");
        var expected = plan.GetString();
        Array.Fill(borrowed, (byte)'x');
        var exported = document.Export();
        Array.Fill(exported, (byte)'y');
        var padded = new byte[1024 * 1024];
        for (var index = 0; index < 5; index++)
        {
            fixture.Document["journalId"] = Guid.NewGuid().ToString("D");
            Array.Fill(padded, (byte)' ');
            Bytes(fixture.Document).CopyTo(padded, 0);
            _ = JournalDocument.ReadBorrowed(padded, contracts);
        }
        Assert.NotSame(document, JournalDocument.ReadBorrowed(original, contracts));
        Assert.Equal(expected, plan.GetString());
        Assert.Equal(original, document.Export());
    }

    [Fact(DisplayName = "A No Effect Commit Requires Both Positive Evidence And An Explicit Receipt")]
    public void RequiresUnexecutedReceipt()
    {
        var fixture = NewFixture();
        fixture.Store.Create(Bytes(fixture.Document));
        Advance(fixture.Document, "committed", "notExecuted");
        Assert.Throws<IOException>(() => fixture.Store.Append(fixture.Id, 1, Bytes(fixture.Document)));
        Assert.Throws<IOException>(() => fixture.Store.Append(fixture.Id, 1, Bytes(fixture.Document), new(true, false, true, false)));
        var withoutReceipt = fixture.Document.DeepClone().AsObject();
        withoutReceipt["receipts"] = new JsonArray();
        Assert.Throws<IOException>(() => fixture.Store.Append(fixture.Id, 1, Bytes(withoutReceipt), new(true, false, false, false)));
        fixture.Store.Append(fixture.Id, 1, Bytes(fixture.Document), new(true, false, false, false));
        Assert.Equal(JournalPhase.Committed, fixture.Store.Read(fixture.Id).Phase);
    }

    [Theory(DisplayName = "Frozen Identity And Prior Receipts Cannot Be Changed")]
    [InlineData("operationId")]
    [InlineData("planPath")]
    [InlineData("planBinding")]
    [InlineData("resourceKeys")]
    [InlineData("receipt")]
    public void FreezesJournalIdentity(string field)
    {
        var fixture = NewFixture();
        fixture.Store.Create(Bytes(fixture.Document));
        Advance(fixture.Document, "applying");
        fixture.Store.Append(fixture.Id, 1, Bytes(fixture.Document));
        Advance(fixture.Document, "applied");
        switch (field)
        {
            case "operationId": fixture.Document[field] = Guid.NewGuid().ToString("D"); break;
            case "planPath": fixture.Document[field] = "blobs/other.json"; break;
            case "planBinding":
                var otherDigest = Convert.ToHexStringLower(SHA256.HashData("another plan"u8));
                fixture.Document["planDigest"] = otherDigest;
                fixture.Document["planPath"] = $"blobs/plans/{otherDigest}.json";
                break;
            case "resourceKeys": fixture.Document[field]!.AsArray().Add("other:resource"); break;
            case "receipt": fixture.Document["receipts"]![0]!["detailCode"] = "changed"; break;
        }
        var before = Fingerprint(fixture.Directory);
        if (field == "planPath")
            Assert.Equal("journal_identity_invalid",
                Assert.Throws<JsonException>(() => fixture.Store.Append(fixture.Id, 2, Bytes(fixture.Document))).Message);
        else
            Assert.Equal(field == "receipt" ? "journal_evidence_changed" : "journal_frozen_identity_changed",
                Assert.Throws<IOException>(() => fixture.Store.Append(fixture.Id, 2, Bytes(fixture.Document))).Message);
        Assert.Equal(before, Fingerprint(fixture.Directory));
        Assert.Equal(2, fixture.Store.Read(fixture.Id).Revision);
    }

    [Theory(DisplayName = "Unrecognized History Is Rejected Without Changing Any Original Byte")]
    [InlineData("unknown-entry")]
    [InlineData("partial-revision")]
    [InlineData("gap")]
    [InlineData("unknown-phase")]
    [InlineData("illegal-edge")]
    public void PreservesUnknownHistory(string fault)
    {
        var fixture = NewFixture();
        fixture.Store.Create(Bytes(fixture.Document));
        Advance(fixture.Document, fault == "illegal-edge" ? "reverted" : "applying");
        var path = Path.Combine(fixture.Directory, fault == "gap" ? "0000000003.json" : "0000000002.json");
        if (fault == "unknown-entry") File.WriteAllText(Path.Combine(fixture.Directory, "unknown.data"), "preserve");
        else if (fault == "partial-revision") File.WriteAllText(path, "{\"format\":");
        else
        {
            if (fault == "unknown-phase") fixture.Document["phase"] = "oldPhase";
            File.WriteAllBytes(path, Bytes(fixture.Document));
        }
        var before = Fingerprint(fixture.Directory);
        if (fault is "partial-revision" or "unknown-phase")
            Assert.ThrowsAny<JsonException>(() => fixture.Store.Read(fixture.Id));
        else
            Assert.Equal(fault == "illegal-edge" ? "journal_transition_rejected" : "journal_unknown_entry_or_revision_gap",
                Assert.Throws<IOException>(() => fixture.Store.Read(fixture.Id)).Message);
        Assert.Equal(before, Fingerprint(fixture.Directory));
    }

    [Fact(DisplayName = "Plan Bytes And Instance Identity Are Checked Before Creating Or Advancing A Journal")]
    public void ChecksPlanIdentity()
    {
        var fixture = NewFixture();
        var other = fixture.Document.DeepClone().AsObject();
        other["instanceId"] = Guid.NewGuid().ToString("D");
        Assert.Throws<IOException>(() => fixture.Store.Create(Bytes(other)));
        Assert.False(Directory.Exists(fixture.Directory));
        fixture.Store.Create(Bytes(fixture.Document));
        File.WriteAllText(fixture.Plan, "changed");
        Advance(fixture.Document, "applying");
        var before = Fingerprint(fixture.Directory);
        Assert.Throws<IOException>(() => fixture.Store.Append(fixture.Id, 1, Bytes(fixture.Document)));
        Assert.Equal(before, Fingerprint(fixture.Directory));
        Assert.Throws<IOException>(() => fixture.Store.Read(fixture.Id));
    }

    [Fact(DisplayName = "Independent Stores Cannot Both Commit The Same Journal Revision")]
    public async Task SerializesRevisionCommits()
    {
        var fixture = NewFixture();
        fixture.Store.Create(Bytes(fixture.Document));
        Assert.Throws<IOException>(() => fixture.Store.Create(Bytes(fixture.Document)));
        Advance(fixture.Document, "applying");
        var bytes = Bytes(fixture.Document);
        using var arrived = new CountdownEvent(8);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            arrived.Signal();
            await start.Task;
            return Record.Exception(() => new JournalStore(fixture.Instance, new ContractReader()).Append(fixture.Id, 1, bytes));
        })).ToArray();
        try { Assert.True(arrived.Wait(TimeSpan.FromSeconds(10))); }
        finally { start.SetResult(); }
        var results = await Task.WhenAll(attempts).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Single(results, result => result is null);
        Assert.All(results.OfType<Exception>(), error => Assert.Equal("journal_revision_conflict", Assert.IsType<IOException>(error).Message));
        Assert.Equal(bytes, fixture.Store.Read(fixture.Id).Export());
    }

    [Fact(DisplayName = "An Independent Reader Waits For The Actual Open Revision To Be Flushed And Published")]
    public async Task WaitsForPublication()
    {
        var fixture = NewFixture();
        fixture.Store.Create(Bytes(fixture.Document));
        Advance(fixture.Document, "applying");
        using var observer = new PausedPublication();
        var appender = new JournalStore(fixture.Instance, new(), observer);
        var append = Task.Run(() => appender.Append(fixture.Id, 1, Bytes(fixture.Document)));
        Task<JournalDocument>? read = null;
        try
        {
            Assert.True(observer.Created.Wait(TimeSpan.FromSeconds(10)));
            Assert.Throws<IOException>(() => File.ReadAllBytes(Path.Combine(fixture.Directory, "0000000002.json")));
            read = Task.Run(() => new JournalStore(fixture.Instance, new(), observer).Read(fixture.Id));
            Assert.Same(observer.Blocked.Task,
                await Task.WhenAny(observer.Blocked.Task, read).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(fixture.Id, await observer.Blocked.Task);
            Assert.False(read.IsCompleted);
        }
        finally { observer.Release.Set(); }
        Assert.Equal(2, (await append.WaitAsync(TimeSpan.FromSeconds(10))).Revision);
        Assert.NotNull(read);
        Assert.Equal(2, (await read.WaitAsync(TimeSpan.FromSeconds(10))).Revision);
    }

    [Fact(DisplayName = "An Abandoned Publication Lock Still Rejects The Actual Incomplete Revision Without Changing Its Bytes")]
    public void RejectsAbandonedRevisions()
    {
        var fixture = NewFixture();
        fixture.Store.Create(Bytes(fixture.Document));
        var pending = Path.Combine(fixture.Directory, "0000000002.json");
        using var acquired = new ManualResetEventSlim();
        Mutex? abandoned = null;
        var thread = new Thread(() =>
        {
            abandoned = new(false, JournalPublicationGate.Name(fixture.Instance, fixture.Id),
                new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
            abandoned.WaitOne();
            File.WriteAllText(pending, "{\"format\":");
            acquired.Set();
        });
        thread.Start();
        Assert.True(acquired.Wait(TimeSpan.FromSeconds(10)));
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        Assert.NotNull(abandoned);
        try
        {
            var before = Fingerprint(fixture.Directory);
            Assert.Throws<JsonException>(() => new JournalStore(fixture.Instance, new()).Read(fixture.Id));
            Assert.Equal(before, Fingerprint(fixture.Directory));
        }
        finally { abandoned.Dispose(); }
    }

    [Theory(DisplayName = "Warm Successor Text Proofs Cannot Hide Changed Earlier History Or Original Plan Bytes")]
    [InlineData("identity")]
    [InlineData("receipt")]
    [InlineData("plan")]
    public void RejectsEarlierTampering(string fault)
    {
        var fixture = NewFixture();
        fixture.Store.Create(Bytes(fixture.Document));
        Advance(fixture.Document, "applying");
        fixture.Store.Append(fixture.Id, 1, Bytes(fixture.Document));
        Advance(fixture.Document, "applied");
        fixture.Store.Append(fixture.Id, 2, Bytes(fixture.Document));
        Assert.Equal(3, new JournalStore(fixture.Instance, new()).Read(fixture.Id).Revision);
        var latestPath = Path.Combine(fixture.Directory, "0000000003.json");
        var originalLatest = File.ReadAllBytes(latestPath);
        if (fault == "plan") File.WriteAllText(fixture.Plan, "{\"fixture\":null}");
        else
        {
            var earlierPath = Path.Combine(fixture.Directory, "0000000002.json");
            var earlier = JsonNode.Parse(File.ReadAllBytes(earlierPath))!.AsObject();
            if (fault == "identity") earlier["operationId"] = Guid.NewGuid().ToString("D");
            else earlier["receipts"]![0]!["detailCode"] = "different_observation";
            File.WriteAllBytes(earlierPath, Bytes(earlier));
        }
        var history = Fingerprint(fixture.Directory);
        var originalPlan = File.ReadAllBytes(fixture.Plan);
        Assert.Equal(originalLatest, File.ReadAllBytes(latestPath));
        Assert.Throws<IOException>(() => new JournalStore(fixture.Instance, new()).Read(fixture.Id));
        Assert.Equal(history, Fingerprint(fixture.Directory));
        Assert.Equal(originalPlan, File.ReadAllBytes(fixture.Plan));
        Assert.Equal(originalLatest, File.ReadAllBytes(latestPath));
    }

    [Theory(DisplayName = "An Explicit Protected Journal Scope Prevents Replacing Prior Inputs And Still Rejects New Entries And Cold Tampering")]
    [InlineData("history")]
    [InlineData("plan")]
    [InlineData("unknown-entry")]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void ProtectsJournalInputs(string fault)
    {
        var fixture = NewFixture();
        fixture.Store.Create(Bytes(fixture.Document));
        Advance(fixture.Document, "applying");
        fixture.Store.Append(fixture.Id, 1, Bytes(fixture.Document));
        using var held = fixture.Store.ProtectReadHistory(fixture.Id);
        Advance(fixture.Document, "applied");
        fixture.Store.Append(fixture.Id, 2, Bytes(fixture.Document));
        Assert.Equal(3, fixture.Store.Read(fixture.Id).Revision);
        Assert.Equal(3, fixture.Store.ReadAllRevisions(fixture.Id).Count);
        if (fault == "unknown-entry")
        {
            using var attributes = DirectoryAttributeScope.Hold(fixture.Instance);
            Assert.Equal(3, fixture.Store.Read(fixture.Id).Revision);
            File.WriteAllText(Path.Combine(fixture.Directory, "unknown.bin"), "preserve");
            var before = Fingerprint(fixture.Directory);
            using (DirectoryAttributeScope.Hold(fixture.Instance))
            {
                DirectoryAttributeScope.Refresh();
                Assert.Equal("journal_protected_history_changed",
                    Assert.Throws<IOException>(() => fixture.Store.Read(fixture.Id)).Message);
            }
            Advance(fixture.Document, "reverting");
            Assert.Throws<IOException>(() => fixture.Store.Append(fixture.Id, 3, Bytes(fixture.Document)));
            Assert.Equal(before, Fingerprint(fixture.Directory));
            held.Dispose();
            Assert.Throws<IOException>(() => new JournalStore(fixture.Instance, new()).Read(fixture.Id));
            Assert.Equal(before, Fingerprint(fixture.Directory));
            return;
        }
        var path = fault == "plan" ? fixture.Plan : Path.Combine(fixture.Directory, "0000000001.json");
        var original = File.ReadAllBytes(path);
        Assert.Throws<IOException>(() => File.WriteAllText(path, "changed"));
        Assert.Throws<IOException>(() => File.Move(path, path + ".replaced"));
        Assert.Throws<IOException>(() => File.Delete(path));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(3, fixture.Store.Read(fixture.Id).Revision);
        held.Dispose();
        File.WriteAllText(path, "changed");
        var changed = File.ReadAllBytes(path);
        if (fault == "plan")
            Assert.Equal("journal_plan_digest_mismatch", Assert.Throws<IOException>(() => new JournalStore(fixture.Instance, new()).Read(fixture.Id)).Message);
        else Assert.ThrowsAny<JsonException>(() => new JournalStore(fixture.Instance, new()).Read(fixture.Id));
        Assert.Equal(changed, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void FallsBackSafely(bool byteLimit)
    {
        var fixture = NewFixture();
        if (byteLimit)
        {
            var resources = new JsonArray();
            for (var index = 0; index < 1500; index++) resources.Add($"fixture:{index:D4}:" + new string('x', 180));
            fixture.Document["resourceKeys"] = resources;
        }
        var current = fixture.Store.Create(Bytes(fixture.Document));
        using var held = fixture.Store.ProtectReadHistory(fixture.Id);
        long total = current.Export().Length;
        var first = Path.Combine(fixture.Directory, "0000000001.json");
        var released = CanWriteRevision(first);
        while (!released && current.Revision <= 256 && total <= 16777216)
        {
            Advance(fixture.Document, "applying");
            var next = Bytes(fixture.Document);
            current = fixture.Store.Append(fixture.Id, current.Revision, next);
            total += next.Length;
            released = CanWriteRevision(first);
        }
        Assert.True(released, "Journal protection must release retained handles within its history budget");
        using (JournalReadScope.Hold(fixture.Store, fixture.Id))
            Assert.Equal(Bytes(fixture.Document), fixture.Store.Read(fixture.Id).Export());
        File.WriteAllText(first, "changed");
        var before = Fingerprint(fixture.Directory);
        Assert.ThrowsAny<JsonException>(() => fixture.Store.Read(fixture.Id));
        Advance(fixture.Document, "applying");
        Assert.ThrowsAny<JsonException>(() => fixture.Store.Append(fixture.Id, current.Revision, Bytes(fixture.Document)));
        Assert.Equal(before, Fingerprint(fixture.Directory));
        Console.WriteLine($"protection fallback: bytes={total}; revisions={current.Revision}; limit={(byteLimit ? "bytes" : "revisions")}");
    }

    private static bool CanWriteRevision(string path)
    {
        try
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            return true;
        }
        catch (IOException) { return false; }
    }

    private sealed class PausedPublication : IJournalPublicationObserver, IDisposable
    {
        internal ManualResetEventSlim Created { get; } = new();
        internal ManualResetEventSlim Release { get; } = new();
        internal TaskCompletionSource<Guid> Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ReadBlocked(Guid journalId) => Blocked.TrySetResult(journalId);
        public void RevisionCreated(string path)
        {
            Created.Set();
            if (!Release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Journal publication fixture was not released");
        }
        public void Dispose() { Created.Dispose(); Release.Dispose(); }
    }

    private static Fixture NewFixture(string kind = "configExchange")
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT") ?? throw new InvalidOperationException(), Guid.NewGuid().ToString("N"));
        var contracts = new ContractReader();
        var instance = new InstanceRoot(contracts).OpenOrCreate(root);
        var id = Guid.NewGuid();
        byte[] plan = "{\"fixture\":true}"u8.ToArray();
        var digest = Convert.ToHexStringLower(SHA256.HashData(plan));
        var planPath = $"blobs/plans/{digest}.json";
        var fullPlan = Path.Combine(root, planPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPlan)!);
        File.WriteAllBytes(fullPlan, plan);
        var document = new JsonObject
        {
            ["format"] = "nexus.execution.journal", ["version"] = 1,
            ["instanceId"] = instance.InstanceId.ToString("D"), ["journalId"] = id.ToString("D"),
            ["operationId"] = Guid.NewGuid().ToString("D"), ["operationKind"] = kind,
            ["phase"] = "prepared", ["revision"] = 1L, ["updatedAt"] = "2026-10-19T00:00:00Z",
            ["planPath"] = planPath, ["planDigest"] = digest, ["resourceKeys"] = new JsonArray("fixture:configuration"),
            ["participants"] = new JsonArray(), ["receipts"] = new JsonArray()
        };
        if (kind == "runAttempt")
        {
            document["runId"] = Guid.NewGuid().ToString("D");
            document["attemptId"] = Guid.NewGuid().ToString("D");
        }
        return new(instance, new JournalStore(instance, contracts), id, document, Path.Combine(root, "journals", id.ToString("D")), fullPlan);
    }

    private static void Advance(JsonObject document, string phase, string effect = "completed")
    {
        document["revision"] = document["revision"]!.GetValue<long>() + 1;
        document["phase"] = phase;
        document["receipts"]!.AsArray().Add(new JsonObject
        {
            ["receiptId"] = Guid.NewGuid().ToString("D"), ["recordedAt"] = "2026-10-19T00:00:00Z",
            ["stepId"] = "fixture-step", ["effect"] = effect, ["detailCode"] = "fixture_observed"
        });
    }

    private static byte[] Bytes(JsonObject document) => JsonSerializer.SerializeToUtf8Bytes(document);
    private static string[] Fingerprint(string directory) => Directory.GetFiles(directory).Order(StringComparer.Ordinal)
        .Select(path => Path.GetFileName(path) + ":" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();
    private sealed record Fixture(RuntimeInstance Instance, JournalStore Store, Guid Id, JsonObject Document, string Directory, string Plan);
}
