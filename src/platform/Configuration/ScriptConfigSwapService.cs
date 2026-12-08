using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Configuration;

public sealed record ConfigurationWriterObservation(Guid InstanceId, Guid JournalId, bool IsComplete, WriterState State);
public sealed record PreparedConfigurationExchange(FrozenConfigurationExchange Plan, string WorkPath,
    PhysicalObjectIdentity WorkIdentity, IReadOnlyList<PhysicalTreeObject> CandidateObjects);

public sealed class ScriptConfigSwapService(FileTreeScanner scanner, RuntimePayloadStore blobs)
{
    public PreparedConfigurationExchange Prepare(FrozenConfigurationExchange plan, ConfigurationWriterObservation writers, CancellationToken cancellationToken)
    {
        VerifyWriters(plan, writers);
        VerifyParent(plan);
        var work = WorkPath(plan);
        ExclusiveDirectory.Create(work);
        var identity = PhysicalObjectIdentity.Read(work);
        var candidate = Path.Combine(work, "candidate");
        blobs.RestoreTree(plan.Candidate, candidate, cancellationToken);
        var objects = PhysicalTreeIdentity.Capture(candidate, plan.Candidate.Snapshot);
        return new(plan, work, identity, objects);
    }

    public void PreserveOriginal(PreparedConfigurationExchange prepared, ConfigurationWriterObservation writers)
    {
        VerifyPrepared(prepared, writers);
        var plan = prepared.Plan;
        var backup = Path.Combine(prepared.WorkPath, "before");
        if (IsMissing(plan.TargetPath) && MatchesRoot(backup, plan.Before.Snapshot.Shape, plan.Before.OriginalIdentity)) return;
        VerifyOriginal(plan, scanner);
        RequireMissing(backup);
        if (plan.Before.Snapshot.Shape == FileObjectKind.Missing) return;
        MoveConfiguration(plan, plan.TargetPath, backup, plan.Before.Snapshot.Shape);
    }

    public void InstallCandidate(PreparedConfigurationExchange prepared, ConfigurationWriterObservation writers)
    {
        VerifyPrepared(prepared, writers);
        var plan = prepared.Plan;
        var candidate = Path.Combine(prepared.WorkPath, "candidate");
        RequireRoot(Path.Combine(prepared.WorkPath, "before"), plan.Before.Snapshot.Shape, plan.Before.OriginalIdentity);
        if (IsMissing(candidate) && MatchesRoot(plan.TargetPath, plan.Candidate.Snapshot.Shape, CandidateIdentity(prepared))) return;
        RequireMissing(plan.TargetPath);
        RequireRoot(candidate, plan.Candidate.Snapshot.Shape, CandidateIdentity(prepared));
        if (plan.Candidate.Snapshot.Shape == FileObjectKind.Missing) return;
        MoveConfiguration(plan, candidate, plan.TargetPath, plan.Candidate.Snapshot.Shape);
    }

    public void RetireCandidate(PreparedConfigurationExchange prepared, ConfigurationWriterObservation writers)
    {
        VerifyPrepared(prepared, writers, restoring: true);
        var plan = prepared.Plan;
        var spent = Path.Combine(prepared.WorkPath, "spent");
        if (IsMissing(plan.TargetPath) && (MatchesRoot(spent, plan.Candidate.Snapshot.Shape, CandidateIdentity(prepared)) ||
            MatchesRoot(Path.Combine(prepared.WorkPath, "candidate"), plan.Candidate.Snapshot.Shape, CandidateIdentity(prepared)))) return;
        if (MatchesRestored(prepared)) return;
        RequireRoot(plan.TargetPath, plan.Candidate.Snapshot.Shape, CandidateIdentity(prepared));
        RequireMissing(spent);
        if (plan.Candidate.Snapshot.Shape == FileObjectKind.Missing) return;
        MoveConfiguration(plan, plan.TargetPath, spent, plan.Candidate.Snapshot.Shape);
    }

    public void RestoreOriginal(PreparedConfigurationExchange prepared, ConfigurationWriterObservation writers)
    {
        VerifyPrepared(prepared, writers, restoring: true);
        var plan = prepared.Plan;
        var backup = Path.Combine(prepared.WorkPath, "before");
        if (MatchesRestored(prepared)) return;
        RequireMissing(plan.TargetPath);
        var staged = RestorePath(prepared);
        if (!IsMissing(staged))
        {
            RequireMissing(backup);
            if (!SameTree(scanner.Capture(staged, default), plan.Before.Snapshot)) throw new IOException("configuration_backup_contents_changed");
            MoveConfiguration(plan, staged, plan.TargetPath, plan.Before.Snapshot.Shape);
            return;
        }
        RequireRoot(backup, plan.Before.Snapshot.Shape, plan.Before.OriginalIdentity);
        if (plan.Before.Snapshot.Shape == FileObjectKind.Missing) return;
        MoveConfiguration(plan, backup, plan.TargetPath, plan.Before.Snapshot.Shape);
    }

    public void VerifyRestored(PreparedConfigurationExchange prepared, ConfigurationWriterObservation writers) =>
        VerifyRestored(prepared, writers, workspaceCleaned: false);

    internal void VerifyRestored(PreparedConfigurationExchange prepared, ConfigurationWriterObservation writers, bool workspaceCleaned)
    {
        var plan = prepared.Plan;
        VerifyWriters(plan, writers);
        VerifyParent(plan);
        if (!workspaceCleaned) VerifyWorkspace(prepared);
        if (!SameTree(scanner.Capture(plan.TargetPath, default), plan.Before.Snapshot))
            throw new IOException("configuration_backup_contents_changed");
        if (workspaceCleaned) RequireMissing(prepared.WorkPath);
        else
        {
            RequireMissing(Path.Combine(prepared.WorkPath, "before"));
            RequireMissing(RestorePath(prepared));
        }
    }

    internal void VerifyEditableScene(PreparedConfigurationExchange prepared, ConfigurationWriterObservation writers)
    {
        VerifyWriters(prepared.Plan, writers);
        VerifyWritableWorkspace(prepared, allowMissingOriginal: true);
    }

    internal void VerifyWritableWorkspace(PreparedConfigurationExchange prepared, bool allowMissingOriginal)
    {
        VerifyWorkspace(prepared);
        var backup = Path.Combine(prepared.WorkPath, "before");
        if (!allowMissingOriginal || !IsMissing(backup))
            RequireRoot(backup, prepared.Plan.Before.Snapshot.Shape, prepared.Plan.Before.OriginalIdentity);
        RequireMissing(Path.Combine(prepared.WorkPath, "candidate"));
        RequireMissing(Path.Combine(prepared.WorkPath, "spent"));
    }

    public bool CanRestore(PreparedConfigurationExchange prepared, ConfigurationWriterObservation writers)
        => InspectRestoration(prepared, writers, false) is null;

    internal string? InspectRestoration(PreparedConfigurationExchange prepared,
        ConfigurationWriterObservation writers, bool hasTrustedCopy)
    {
        VerifyPrepared(prepared, writers, restoring: true);
        return InspectScene(prepared, hasTrustedCopy);
    }

    internal void PrepareRestoration(PreparedConfigurationExchange prepared, ConfigurationWriterObservation writers, Action<string>? copyBackup)
    {
        VerifyPrepared(prepared, writers, restoring: true);
        if (copyBackup is null || prepared.Plan.Before.Snapshot.Shape == FileObjectKind.Missing || MatchesRestored(prepared) ||
            !IsMissing(Path.Combine(prepared.WorkPath, "before"))) return;
        var staged = RestorePath(prepared);
        if (IsMissing(staged)) copyBackup(staged);
    }

    private string? InspectScene(PreparedConfigurationExchange prepared, bool hasTrustedCopy)
    {
        const string unverified = "configuration_state_unverified";
        var plan = prepared.Plan;
        var backup = Path.Combine(prepared.WorkPath, "before");
        var candidate = Path.Combine(prepared.WorkPath, "candidate");
        var spent = Path.Combine(prepared.WorkPath, "spent");
        var target = scanner.Capture(plan.TargetPath, default);
        var backupMissing = IsMissing(backup);
        var stageMissing = IsMissing(RestorePath(prepared));
        var targetCandidate = SameTree(target, plan.Candidate.Snapshot) && MatchesRoot(plan.TargetPath, target.Shape, CandidateIdentity(prepared));
        var restored = backupMissing && stageMissing && SameTree(target, plan.Before.Snapshot) &&
            (plan.Candidate.Snapshot.Shape == FileObjectKind.Missing || !targetCandidate);
        if (!restored && !targetCandidate && target.Shape != FileObjectKind.Missing) return unverified;
        if (!backupMissing && !Matches(backup, plan.Before.Snapshot, plan.Before.OriginalObjects)) return unverified;
        var candidateReady = Matches(candidate, plan.Candidate.Snapshot, prepared.CandidateObjects);
        var candidateSpent = Matches(spent, plan.Candidate.Snapshot, prepared.CandidateObjects);
        if (!candidateReady && !IsMissing(candidate) || !candidateSpent && !IsMissing(spent)) return unverified;
        if (plan.Candidate.Snapshot.Shape != FileObjectKind.Missing &&
            (targetCandidate ? 1 : 0) + (candidateReady ? 1 : 0) + (candidateSpent ? 1 : 0) != 1) return unverified;
        if (!stageMissing)
        {
            if (!backupMissing || !hasTrustedCopy || plan.Before.Snapshot.Shape == FileObjectKind.Missing) return unverified;
            if (!SameTree(scanner.Capture(RestorePath(prepared), default), plan.Before.Snapshot)) return unverified;
        }
        return plan.Before.Snapshot.Shape != FileObjectKind.Missing && backupMissing && !restored && !hasTrustedCopy ?
            "configuration_original_lost" : null;
    }

    private static void MoveConfiguration(FrozenConfigurationExchange plan, string source, string destination,
        FileObjectKind shape) => ConfigurationFileTree.RetrySharing(() =>
    {
        var root = Path.GetDirectoryName(plan.TargetPath)!;
        source = PathGuard.Resolve(root, source);
        destination = PathGuard.Resolve(root, destination);
        if (shape == FileObjectKind.Directory) Directory.Move(source, destination);
        else File.Move(source, destination);
        return true;
    });

    private bool MatchesRestored(PreparedConfigurationExchange prepared)
    {
        var plan = prepared.Plan;
        if (plan.Candidate.Snapshot.Shape != FileObjectKind.Missing &&
            MatchesRoot(plan.TargetPath, plan.Candidate.Snapshot.Shape, CandidateIdentity(prepared))) return false;
        if (!IsMissing(Path.Combine(prepared.WorkPath, "before")) || !IsMissing(RestorePath(prepared))) return false;
        return SameTree(scanner.Capture(prepared.Plan.TargetPath, default), prepared.Plan.Before.Snapshot);
    }

    private static string RestorePath(PreparedConfigurationExchange prepared) => PathGuard.Resolve(prepared.WorkPath, "restore");

    private static void VerifyPrepared(PreparedConfigurationExchange prepared, ConfigurationWriterObservation writers, bool restoring = false)
    {
        VerifyWriters(prepared.Plan, writers);
        VerifyWorkspace(prepared, restoring);
    }

    private static void VerifyWorkspace(PreparedConfigurationExchange prepared, bool restoring = false)
    {
        VerifyParent(prepared.Plan);
        if (prepared.WorkPath != WorkPath(prepared.Plan) || PhysicalObjectIdentity.Read(prepared.WorkPath) != prepared.WorkIdentity ||
            prepared.WorkIdentity.VolumeSerial != prepared.Plan.ParentIdentity.VolumeSerial)
            throw new IOException("configuration_work_identity_changed");
        var known = new HashSet<string>(["candidate", "before", "spent"], StringComparer.Ordinal);
        if (restoring) known.Add("restore");
        if (Directory.EnumerateFileSystemEntries(prepared.WorkPath).Any(path => !known.Contains(Path.GetFileName(path))))
            throw new IOException("configuration_work_unknown_entry");
    }

    private static void VerifyWriters(FrozenConfigurationExchange plan, ConfigurationWriterObservation writers)
    {
        if (writers.InstanceId != plan.InstanceId || writers.JournalId != plan.JournalId || !writers.IsComplete || writers.State != WriterState.Stopped)
            throw new IOException("configuration_writer_stop_unconfirmed");
    }

    private static void VerifyParent(FrozenConfigurationExchange plan)
    {
        var target = PhysicalPathPolicy.NormalizeWithoutLinks(plan.TargetPath);
        if (PhysicalObjectIdentity.Read(Path.GetDirectoryName(target)!) != plan.ParentIdentity)
            throw new IOException("configuration_parent_identity_changed");
    }

    internal static void VerifyOriginal(FrozenConfigurationExchange plan, FileTreeScanner scanner)
    {
        VerifyParent(plan);
        var actual = scanner.Capture(plan.TargetPath, default);
        if (!SameTree(actual, plan.Before.Snapshot) ||
            !PhysicalTreeIdentity.Capture(plan.TargetPath, actual).SequenceEqual(plan.Before.OriginalObjects))
            throw new IOException("configuration_tree_or_identity_changed");
    }

    private bool Matches(string path, FileTreeSnapshot expected, IReadOnlyList<PhysicalTreeObject> identities)
    {
        var actual = scanner.Capture(path, default);
        return SameTree(actual, expected) && PhysicalTreeIdentity.Capture(path, actual).SequenceEqual(identities);
    }

    private static PhysicalObjectIdentity? CandidateIdentity(PreparedConfigurationExchange prepared) =>
        prepared.CandidateObjects.SingleOrDefault(item => item.RelativePath.Length == 0)?.Identity;

    private static void RequireRoot(string path, FileObjectKind kind, PhysicalObjectIdentity? identity)
    {
        if (!MatchesRoot(path, kind, identity)) throw new IOException("configuration_tree_or_identity_changed");
    }

    private static bool MatchesRoot(string path, FileObjectKind kind, PhysicalObjectIdentity? identity)
    {
        if (IsMissing(path)) return kind == FileObjectKind.Missing;
        return kind != FileObjectKind.Missing && Directory.Exists(path) == (kind == FileObjectKind.Directory) &&
            PhysicalObjectIdentity.Read(path) == identity;
    }

    private static bool SameTree(FileTreeSnapshot actual, FileTreeSnapshot expected) =>
        actual.Shape == expected.Shape && actual.Entries.SequenceEqual(expected.Entries);

    private static bool IsMissing(string path)
    {
        var full = PhysicalPathPolicy.NormalizeWithoutLinks(path);
        try
        {
            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) throw new IOException("snapshot_link_rejected");
            return false;
        }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
    }

    private static void RequireMissing(string path)
    {
        if (!IsMissing(path)) throw new IOException("configuration_destination_not_empty");
    }

    private static string WorkPath(FrozenConfigurationExchange plan) => PhysicalPathPolicy.NormalizeWithoutLinks(
        Path.Combine(Path.GetDirectoryName(plan.TargetPath)!, ".nexus-" + plan.JournalId.ToString("D")));
}
