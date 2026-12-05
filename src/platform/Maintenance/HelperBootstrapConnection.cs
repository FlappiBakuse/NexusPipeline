using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using NexusPipeline.Platform.Networking;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Maintenance;

[SupportedOSPlatform("windows")]
internal sealed class HelperBootstrapConnection : IDisposable
{
    private readonly NativeClientBinding _parent;
    private readonly NamedPipeClientStream _pipe;
    internal MaintenanceRegisteredActor Actor { get; }
    internal MaintenanceStartupOrigin Origin { get; }

    private HelperBootstrapConnection(MaintenanceRegisteredActor actor, NativeClientBinding parent, NamedPipeClientStream pipe,
        MaintenanceStartupOrigin origin)
    { Actor = actor; _parent = parent; _pipe = pipe; Origin = origin; }

    internal static async Task<HelperBootstrapConnection> ConnectAsync(MaintenanceBootstrapPayload bootstrap,
        string pipeName, string jobName, CancellationToken cancellation)
    {
        if (pipeName is not { Length: >= 1 and <= 180 } || pipeName.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-'))) throw Invalid();
        var producers = HelperPeerReader.Read(bootstrap);
        var actor = MaintenanceRegisteredActor.BindCurrent(bootstrap, producers.WriterId, jobName);
        NativeClientBinding? parent = null; NamedPipeClientStream? pipe = null; MaintenanceStartupOrigin? origin = null;
        try
        {
            parent = new(producers.Parent);
            pipe = new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(cancellation).ConfigureAwait(false);
            RequireParent(pipe, parent, producers.Parent.ProcessId);
            var challenge = MaintenanceHelperFrames.ReadChallenge(await MaintenanceStartupFrames.ReadAsync(pipe, cancellation).ConfigureAwait(false));
            if (challenge.Binding != MaintenanceHelperFrames.Binding(bootstrap.Inputs) || challenge.WriterId != actor.Writer.WriterId ||
                challenge.JobName != actor.JobName) throw Invalid();
            actor.RequireBound(); RequireParent(pipe, parent, producers.Parent.ProcessId);
            origin = await MaintenanceStartupOrigin.ReceiveSuccessorAsync(pipe, parent, producers.Parent, challenge.JobHandle, cancellation).ConfigureAwait(false);
            await MaintenanceStartupFrames.WriteAsync(pipe, MaintenanceHelperFrames.Encode(MaintenanceHelperFrames.Ready(challenge)), cancellation).ConfigureAwait(false);
            var acknowledgement = new byte[1]; await pipe.ReadExactlyAsync(acknowledgement, cancellation).ConfigureAwait(false);
            actor.RequireBound();
            if (acknowledgement[0] != 1) throw Invalid();
            return new(actor, parent, pipe, origin);
        }
        catch
        {
            try { pipe?.Dispose(); } finally { try { parent?.Dispose(); } finally { try { origin?.Dispose(); } finally { actor.ReleaseJobToProcessExit(); } } }
            throw;
        }
    }

    internal async Task AwaitParentAsync(CancellationToken cancellation)
    {
        await _parent.WaitForExitAsync(cancellation).ConfigureAwait(false);
        // The verified parent's image lease must close before its payload tree can move.
        _parent.Dispose();
    }

    private static void RequireParent(NamedPipeClientStream pipe, NativeClientBinding parent, int processId)
    {
        if (!parent.IsLive || !GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var actual) || actual != processId) throw Invalid();
    }

    public void Dispose()
    {
        try { _pipe.Dispose(); } finally { try { _parent.Dispose(); } finally { try { Origin.Dispose(); } finally { Actor.ReleaseJobToProcessExit(); } } }
    }
    private static IOException Invalid() => new("maintenance_helper_bootstrap_unbound");

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int processId);
}

internal sealed record MaintenanceHelperPeers(Guid WriterId, ProcessIdentity Parent);

[SupportedOSPlatform("windows")]
internal static class HelperPeerReader
{
    internal static MaintenanceHelperPeers Read(MaintenanceBootstrapPayload bootstrap)
    {
        bootstrap.RequireCurrent();
        var current = ProcessIdentityReader.Read(Environment.ProcessId); bootstrap.RequireHelper(current);
        using var connection = DatabaseConnections.Open(bootstrap.Inputs.Database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT writer_id,process_id,created_file_time,image_path,image_sha256,user_sid,elevated " +
            "FROM main.journal_writers WHERE journal_id=$journal LIMIT 3;";
        command.Parameters.AddWithValue("$journal", bootstrap.Inputs.Plan.JournalId.ToString("D"));
        var writers = new List<JournalWriter>();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) writers.Add(new(Guid.Parse(rows.GetString(0)), new(rows.GetInt32(1), DateTime.FromFileTimeUtc(rows.GetInt64(2)),
                rows.GetString(3), rows.GetString(4), rows.GetString(5), rows.GetInt64(6) == 1)));
        if (writers.Count != 2) throw Invalid();
        var self = writers.SingleOrDefault(item => item.Process == current) ?? throw Invalid();
        var parent = writers.Single(item => item.WriterId != self.WriterId).Process;
        if (parent.UserSid != current.UserSid || parent.IsElevated != current.IsElevated) throw Invalid();
        var relative = Path.GetRelativePath(bootstrap.Inputs.Plan.TargetPath, parent.ImagePath).Replace('\\', '/');
        PhysicalPathPolicy.ValidateRelativePath(relative);
        var file = bootstrap.Inputs.Plan.Before.Snapshot.Entries.SingleOrDefault(item => item.RelativePath == relative) ?? throw Invalid();
        if (file.Kind != FileObjectKind.File || file.Sha256 != parent.ImageSha256 || !relative.EndsWith(".exe", StringComparison.Ordinal)) throw Invalid();
        var content = bootstrap.Inputs.Plan.Before.Contents.SingleOrDefault(item => item.SizeBytes == file.SizeBytes && item.Sha256 == file.Sha256) ?? throw Invalid();
        using var input = new RuntimePayloadStore(bootstrap.Inputs.Instance, bootstrap.Inputs.Contracts).OpenVerified(content);
        UpdateBuildProfile.RequireBundle(input, "NexusPipeline.Host.dll", bootstrap.Inputs.Manifest.Profile);
        bootstrap.RequireCurrent();
        return new(self.WriterId, parent);
    }
    private static IOException Invalid() => new("maintenance_helper_parent_unbound");
}
