using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
internal sealed class ExtensionDirectoryExchange(RuntimeInstance instance, string directory, string id, Guid operation)
{
    private sealed record Journal(Guid Operation, PhysicalObjectIdentity Work, PhysicalObjectIdentity? Original,
        PhysicalObjectIdentity? Candidate, bool Prepared);

    private string Work => PathGuard.Resolve(directory, $".apply-{operation:N}");
    internal string Staging => PathGuard.Resolve(Work, "staging");
    private string Backup => PathGuard.Resolve(Work, "backup");
    private string Target => PathGuard.Resolve(directory, id);
    private string Record => PathGuard.Resolve(RecordRoot(instance), id + ".json");
    private Journal? _journal;
    private Journal State => _journal ?? throw new InvalidOperationException("extension_exchange_not_registered");

    private static string RecordRoot(RuntimeInstance instance) => PathGuard.Resolve(instance.RuntimeRoot, "state/extension-exchanges");

    internal static IEnumerable<(string ExtensionId, Guid Operation, ExtensionDirectoryExchange Exchange)> ReadPending(
        RuntimeInstance instance, string directory)
    {
        var records = RecordRoot(instance);
        if (!Directory.Exists(records)) yield break;
        foreach (var path in Directory.EnumerateFiles(records, "*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(path);
            ExtensionIdentifiers.Require(id);
            Journal journal;
            using (var input = File.OpenRead(PathGuard.Resolve(records, path)))
                journal = JsonSerializer.Deserialize<Journal>(input, RuntimeDocumentFile.Json) ?? throw Invalid();
            if (journal.Operation == Guid.Empty || journal.Work is null) throw Invalid();
            yield return (id, journal.Operation, new(instance, directory, id, journal.Operation) { _journal = journal });
        }
    }

    internal void Register(PhysicalObjectIdentity? original)
    {
        if (Path.Exists(Record)) throw new IOException("extension_installation_recovery_pending");
        Directory.CreateDirectory(RecordRoot(instance));
        var work = Work;
        ExclusiveDirectory.Create(work);
        Save(new(operation, PhysicalObjectIdentity.Read(work), original, null, false));
    }

    internal void Prepare(PhysicalObjectIdentity? candidate)
    {
        RequireWork();
        Require(Staging, candidate);
        Save(State with { Candidate = candidate, Prepared = true });
    }

    internal void Swap()
    {
        RequireWork();
        Require(Target, State.Original);
        Require(Backup, null);
        Require(Staging, State.Candidate);
        if (State.Original is not null) Directory.Move(Target, Backup);
        if (State.Candidate is not null) Directory.Move(Staging, Target);
    }

    internal bool Restore()
    {
        if (!State.Prepared) return false;
        RequireWork();
        var backup = Read(Backup);
        var target = Read(Target);
        if (backup is not null && backup != State.Original) throw Invalid();
        var installedCandidate = State.Candidate is not null && target == State.Candidate;
        if (installedCandidate)
        {
            if (backup != State.Original) throw Invalid();
            Require(Staging, null);
            Directory.Move(Target, Staging);
            target = null;
        }
        if (backup is not null)
        {
            if (target is not null) throw Invalid();
            Directory.Move(Backup, Target);
            return true;
        }
        if (target != State.Original) throw Invalid();
        return installedCandidate;
    }

    internal void Cleanup(bool published = false)
    {
        var work = Work;
        if (Path.Exists(work))
        {
            RequireWork();
            if (published) Require(Target, State.Candidate);
            var backup = Read(Backup);
            if (backup is not null && (!published || backup != State.Original)) throw Invalid();
            if (State.Prepared)
            {
                var staging = Read(Staging);
                if (staging is not null && (published || staging != State.Candidate)) throw Invalid();
            }
            OwnedDirectoryTree.DeleteDirectory(work);
        }
        File.Delete(Record);
    }

    private void Save(Journal journal)
    {
        RuntimeDocumentFile.Replace(Record, RuntimeDocumentFile.Encode(journal), durable: true);
        _journal = journal;
    }

    private void RequireWork() => Require(Work, State.Work);

    private static void Require(string path, PhysicalObjectIdentity? expected)
    {
        if (Read(path) != expected) throw Invalid();
    }

    internal static PhysicalObjectIdentity? Read(string path) => Directory.Exists(path) ? PhysicalObjectIdentity.Read(path) :
        Path.Exists(path) ? throw Invalid() : null;

    private static IOException Invalid() => new("extension_exchange_identity_changed");
}
