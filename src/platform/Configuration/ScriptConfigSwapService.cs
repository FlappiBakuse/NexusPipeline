using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Configuration;

public sealed record ConfigurationWriterObservation(Guid InstanceId, Guid JournalId, bool IsComplete, WriterState State);
public sealed record PreparedConfigurationExchange(FrozenConfigurationExchange Plan, string WorkPath,
    PhysicalObjectIdentity WorkIdentity, IReadOnlyList<PhysicalTreeObject> CandidateObjects);

public sealed class ScriptConfigSwapService(FileTreeScanner scanner, RuntimeTreeTransfer archive)
{
    public PreparedConfigurationExchange Prepare(FrozenConfigurationExchange plan, ConfigurationWriterObservation writers, CancellationToken cancellationToken)
    {
        using var parentLease = StableDirectoryLease.Acquire(Path.GetDirectoryName(plan.TargetPath)!);
        VerifyWriters(plan, writers);
        VerifyParent(plan);
        VerifyTree(plan.TargetPath, plan.Before.Snapshot, plan.Before.OriginalObjects);
        var work = WorkPath(plan);
        ExclusiveDirectory.Create(work);
        var identity = PhysicalObjectIdentity.Read(work);
        var candidate = Path.Combine(work, "candidate");
        archive.MaterializeNew(plan.Candidate, candidate, cancellationToken);
        var objects = PhysicalTreeIdentity.Capture(candidate, plan.Candidate.Snapshot);
        return new(plan, work, identity, objects);
    }

    public void PreserveOriginal(PreparedConfigurationExchange prepared, ConfigurationWriterObservation writers)
    {
        using var pathLease = StableDirectoryLease.Acquire(prepared.WorkPath);
        VerifyPrepared(prepared, writers);
        var plan = prepared.Plan;
        var backup = Path.Combine(prepared.WorkPath, "before");
        if (Matches(backup, plan.Before.Snapshot, plan.Before.OriginalObjects) && IsMissing(plan.TargetPath)) return;
        VerifyTree(plan.TargetPath, plan.Before.Snapshot, plan.Before.OriginalObjects);
        RequireMissing(backup);
        if (plan.Before.Snapshot.Shape == FileObjectKind.Missing) return;
        MoveConfiguration(new(plan.TargetPath, plan.ParentIdentity, plan.Before.OriginalIdentity!,
            backup, prepared.WorkIdentity, plan.Before.Snapshot.Shape));
        VerifyTree(backup, plan.Before.Snapshot, plan.Before.OriginalObjects);
    }

    public void InstallCandidate(PreparedConfigurationExchange prepared, ConfigurationWriterObservation writers)
    {
        using var pathLease = StableDirectoryLease.Acquire(prepared.WorkPath);
        VerifyPrepared(prepared, writers);
        var plan = prepared.Plan;
        var candidate = Path.Combine(prepared.WorkPath, "candidate");
        VerifyTree(Path.Combine(prepared.WorkPath, "before"), plan.Before.Snapshot, plan.Before.OriginalObjects);
        if (Matches(plan.TargetPath, plan.Candidate.Snapshot, prepared.CandidateObjects) && IsMissing(candidate)) return;
        RequireMissing(plan.TargetPath);
        VerifyTree(candidate, plan.Candidate.Snapshot, prepared.CandidateObjects);
        if (plan.Candidate.Snapshot.Shape == FileObjectKind.Missing) return;
        var identity = prepared.CandidateObjects.Single(item => item.RelativePath.Length == 0).Identity;
        MoveConfiguration(new(candidate, prepared.WorkIdentity, identity,
            plan.TargetPath, plan.ParentIdentity, plan.Candidate.Snapshot.Shape));
        VerifyTree(plan.TargetPath, plan.Candidate.Snapshot, prepared.CandidateObjects);
    }

    public void RetireCandidate(PreparedConfigurationExchange prepared, ConfigurationWriterObservation writers)
    {
        using var pathLease = StableDirectoryLease.Acquire(prepared.WorkPath);
        VerifyPrepared(prepared, writers, restoring: true);
        var plan = prepared.Plan;
        var spent = Path.Combine(prepared.WorkPath, "spent");
        if (MatchesRestored(prepared)) return;
        if (IsMissing(plan.TargetPath) && (Matches(spent, plan.Candidate.Snapshot, prepared.CandidateObjects) ||
            Matches(Path.Combine(prepared.WorkPath, "candidate"), plan.Candidate.Snapshot, prepared.CandidateObjects))) return;
        VerifyTree(plan.TargetPath, plan.Candidate.Snapshot, prepared.CandidateObjects);
        RequireMissing(spent);
        if (plan.Candidate.Snapshot.Shape == FileObjectKind.Missing) return;
        var identity = prepared.CandidateObjects.Single(item => item.RelativePath.Length == 0).Identity;
        MoveConfiguration(new(plan.TargetPath, plan.ParentIdentity, identity,
            spent, prepared.WorkIdentity, plan.Candidate.Snapshot.Shape));
        VerifyTree(spent, plan.Candidate.Snapshot, prepared.CandidateObjects);
    }

    public void RestoreOriginal(PreparedConfigurationExchange prepared, ConfigurationWriterObservation writers)
    {
        using var pathLease = StableDirectoryLease.Acquire(prepared.WorkPath);
        VerifyPrepared(prepared, writers, restoring: true);
        var plan = prepared.Plan;
        var backup = Path.Combine(prepared.WorkPath, "before");
        if (MatchesRestored(prepared)) return;
        RequireMissing(plan.TargetPath);
        var staged = RestorePath(prepared);
        if (!IsMissing(staged))
        {
            RequireMissing(backup);
            PhysicalObjectIdentity identity;
            using (HoldOriginalContent(staged, prepared.WorkIdentity, plan.Before.Snapshot, out var captured))
                identity = captured.Objects[0].Identity;
            MoveConfiguration(new(staged, prepared.WorkIdentity, identity,
                plan.TargetPath, plan.ParentIdentity, plan.Before.Snapshot.Shape));
            return;
        }
        VerifyTree(backup, plan.Before.Snapshot, plan.Before.OriginalObjects);
        if (plan.Before.Snapshot.Shape == FileObjectKind.Missing) return;
        MoveConfiguration(new(backup, prepared.WorkIdentity, plan.Before.OriginalIdentity!,
            plan.TargetPath, plan.ParentIdentity, plan.Before.Snapshot.Shape));
        VerifyTree(plan.TargetPath, plan.Before.Snapshot, plan.Before.OriginalObjects);
    }

    public void VerifyRestored(PreparedConfigurationExchange prepared, ConfigurationWriterObservation writers)
    {
        using var held = HoldRestored(prepared, writers, false);
    }

    internal TreeReadLease HoldRestored(PreparedConfigurationExchange prepared, ConfigurationWriterObservation writers, bool workspaceCleaned)
    {
        using var pathLease = workspaceCleaned ? null : StableDirectoryLease.Acquire(prepared.WorkPath);
        var plan = prepared.Plan;
        VerifyWriters(plan, writers);
        if (!workspaceCleaned) VerifyWorkspace(prepared);
        var target = HoldOriginalContent(plan.TargetPath, plan.ParentIdentity, plan.Before.Snapshot, out _);
        try
        {
            if (workspaceCleaned) RequireMissing(prepared.WorkPath);
            else
            {
                RequireMissing(Path.Combine(prepared.WorkPath, "before"));
                RequireMissing(RestorePath(prepared));
            }
            return target;
        }
        catch { target.Dispose(); throw; }
    }

    internal void VerifyEditableScene(PreparedConfigurationExchange prepared, ConfigurationWriterObservation writers)
    {
        VerifyWriters(prepared.Plan, writers);
        using var held = HoldWritableWorkspace(prepared, allowMissingOriginal: true);
    }

    internal IDisposable HoldWritableWorkspace(PreparedConfigurationExchange prepared, bool allowMissingOriginal)
    {
        var path = StableDirectoryLease.Acquire(prepared.WorkPath);
        try
        {
            VerifyWorkspace(prepared);
            var backup = Path.Combine(prepared.WorkPath, "before");
            var beforeTree = allowMissingOriginal && IsMissing(backup) ? new ArchivedFileTree(new(FileObjectKind.Missing, []), [], []) : prepared.Plan.Before;
            var before = TreeReadLease.Acquire(backup, prepared.WorkIdentity, beforeTree);
            try
            {
                RequireMissing(Path.Combine(prepared.WorkPath, "candidate")); RequireMissing(Path.Combine(prepared.WorkPath, "spent"));
                return new WritableWorkspaceLease(path, before);
            }
            catch { before.Dispose(); throw; }
        }
        catch { path.Dispose(); throw; }
    }

    public bool CanRestore(PreparedConfigurationExchange prepared, ConfigurationWriterObservation writers)
        => InspectRestoration(prepared, writers, false) is null;

    internal string? InspectRestoration(PreparedConfigurationExchange prepared,
        ConfigurationWriterObservation writers, bool hasTrustedCopy)
    {
        using var pathLease = StableDirectoryLease.Acquire(prepared.WorkPath);
        VerifyPrepared(prepared, writers, restoring: true);
        return InspectScene(prepared, hasTrustedCopy);
    }

    internal void PrepareRestoration(PreparedConfigurationExchange prepared, ConfigurationWriterObservation writers, Action<string>? copyBackup)
    {
        using var pathLease = StableDirectoryLease.Acquire(prepared.WorkPath);
        VerifyPrepared(prepared, writers, restoring: true);
        if (InspectScene(prepared, copyBackup is not null) is { } failure) throw new IOException(failure);
        if (copyBackup is null || prepared.Plan.Before.Snapshot.Shape == FileObjectKind.Missing || MatchesRestored(prepared) ||
            !IsMissing(Path.Combine(prepared.WorkPath, "before"))) return;
        var staged = RestorePath(prepared);
        if (IsMissing(staged)) copyBackup(staged);
        using var held = HoldOriginalContent(staged, prepared.WorkIdentity, prepared.Plan.Before.Snapshot, out _);
    }

    private string? InspectScene(PreparedConfigurationExchange prepared, bool hasTrustedCopy)
    {
        const string unverified = "configuration_state_unverified";
        var plan = prepared.Plan;
        var backup = Path.Combine(prepared.WorkPath, "before");
        var candidate = Path.Combine(prepared.WorkPath, "candidate");
        var spent = Path.Combine(prepared.WorkPath, "spent");
        using var held = TreeReadLease.Capture(plan.TargetPath, plan.ParentIdentity, scanner, CancellationToken.None,
            "configuration.scene.hash", out var target, null);
        var backupMissing = IsMissing(backup);
        var stageMissing = IsMissing(RestorePath(prepared));
        var restored = backupMissing && stageMissing && SameTree(target.Snapshot, plan.Before.Snapshot);
        var targetCandidate = SameTree(target.Snapshot, plan.Candidate.Snapshot) && target.Objects.SequenceEqual(prepared.CandidateObjects);
        if (!restored && !targetCandidate && target.Snapshot.Shape != FileObjectKind.Missing) return unverified;
        if (!backupMissing && !Matches(backup, plan.Before.Snapshot, plan.Before.OriginalObjects)) return unverified;
        var candidateReady = Matches(candidate, plan.Candidate.Snapshot, prepared.CandidateObjects);
        var candidateSpent = Matches(spent, plan.Candidate.Snapshot, prepared.CandidateObjects);
        if (!candidateReady && !IsMissing(candidate) || !candidateSpent && !IsMissing(spent)) return unverified;
        if (plan.Candidate.Snapshot.Shape != FileObjectKind.Missing &&
            (targetCandidate ? 1 : 0) + (candidateReady ? 1 : 0) + (candidateSpent ? 1 : 0) != 1) return unverified;
        if (!stageMissing)
        {
            if (!backupMissing || !hasTrustedCopy || plan.Before.Snapshot.Shape == FileObjectKind.Missing) return unverified;
            using var staged = HoldOriginalContent(RestorePath(prepared), prepared.WorkIdentity, plan.Before.Snapshot, out _);
        }
        return plan.Before.Snapshot.Shape != FileObjectKind.Missing && backupMissing && !restored && !hasTrustedCopy ?
            "configuration_original_lost" : null;
    }

    private static void MoveConfiguration(FileObjectMove move) => ConfigurationFileTree.RetrySharing(() =>
    {
        PhysicalObjectMove.MoveVerified(move, null);
        return true;
    });

    private bool MatchesRestored(PreparedConfigurationExchange prepared)
    {
        if (!IsMissing(Path.Combine(prepared.WorkPath, "before")) || !IsMissing(RestorePath(prepared))) return false;
        return SameTree(scanner.Capture(prepared.Plan.TargetPath, default), prepared.Plan.Before.Snapshot);
    }

    private TreeReadLease HoldOriginalContent(string path, PhysicalObjectIdentity parent, FileTreeSnapshot expected, out TreeReadLease.CapturedTree actual)
    {
        var held = TreeReadLease.Capture(path, parent, scanner, default, "configuration.scene.hash", out actual, null);
        if (SameTree(actual.Snapshot, expected)) return held;
        held.Dispose();
        throw new IOException("configuration_backup_contents_changed");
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

    private void VerifyTree(string path, FileTreeSnapshot expected, IReadOnlyList<PhysicalTreeObject> identities)
    {
        if (!Matches(path, expected, identities)) throw new IOException("configuration_tree_or_identity_changed");
    }

    private bool Matches(string path, FileTreeSnapshot expected, IReadOnlyList<PhysicalTreeObject> identities)
    {
        using var held = TreeReadLease.Capture(path, PhysicalObjectIdentity.Read(Path.GetDirectoryName(path)!), scanner,
            CancellationToken.None, "configuration.scene.hash", out var actual, null);
        return SameTree(actual.Snapshot, expected) && actual.Objects.SequenceEqual(identities);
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

    private sealed class WritableWorkspaceLease(IDisposable path, IDisposable before) : IDisposable
    {
        public void Dispose() { before.Dispose(); path.Dispose(); }
    }
}
