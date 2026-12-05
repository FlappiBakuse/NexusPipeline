using NexusPipeline.Core.Records;
using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Records;

internal static class RunMediaRetention
{
    private static readonly object Gate = new();
    private static readonly Dictionary<(Guid Instance, Guid Run), int> OpenRuns = [];
    internal static event Action<Guid>? ReadersReleased;

    internal static IDisposable Hold(RuntimeInstance instance, Guid run)
    {
        var key = (instance.InstanceId, run);
        lock (Gate)
        {
            var readers = OpenRuns.GetValueOrDefault(key);
            if (readers < 0) throw new RetiredContentException();
            OpenRuns[key] = checked(readers + 1);
            return new Lease(key);
        }
    }

    internal static bool IsRetired(RuntimeInstance instance, Guid run, RetirementContentKind kind)
    {
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        using var command = DatabaseConnections.Command(connection, null,
            "SELECT 1 FROM run_media_retirements WHERE run_id=$run AND kind=$kind;");
        command.Parameters.AddWithValue("$run", run.ToString("D"));
        command.Parameters.AddWithValue("$kind", (int)kind);
        return command.ExecuteScalar() is not null;
    }

    internal static void Retire(RuntimeInstance instance, RunSummary summary, RetirementContentKind kind)
    {
        var location = RunFileLocation.Create(instance, summary.Record.FinalAttempt.RunId, summary.StartedAt, summary.Name);
        var key = (instance.InstanceId, location.RunId);
        lock (Gate)
        {
            if (OpenRuns.ContainsKey(key)) throw new IOException("record_retirement_media_in_use");
            OpenRuns.Add(key, -1);
        }
        try
        {
            if (!summary.RetiredMedia.Contains(kind))
            {
                RunSummaryArchive.Publish(instance, summary with { RetiredMedia = [.. summary.RetiredMedia, kind] });
            }
            using (var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: false))
                MarkInside(connection, null, location.RunId, kind);
            var directory = kind == RetirementContentKind.Logs ? location.Directory : location.Screenshots(instance);
            var extension = kind == RetirementContentKind.Logs ? ".log" : ".png";
            if (!Directory.Exists(directory)) return;
            foreach (var file in Directory.EnumerateFiles(PhysicalPathPolicy.NormalizeWithoutLinks(directory), "*" + extension))
            {
                if (!Path.GetExtension(file).Equals(extension, StringComparison.OrdinalIgnoreCase))
                    continue;
                File.Delete(PhysicalPathPolicy.NormalizeWithoutLinks(file));
            }
        }
        finally { lock (Gate) OpenRuns.Remove(key); }
    }

    internal static void MarkInside(SqliteConnection connection, SqliteTransaction? transaction, Guid run, RetirementContentKind kind)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "INSERT INTO run_media_retirements VALUES($run,$kind) ON CONFLICT DO NOTHING;");
        command.Parameters.AddWithValue("$run", run.ToString("D"));
        command.Parameters.AddWithValue("$kind", (int)kind);
        command.ExecuteNonQuery();
    }

    private sealed class Lease((Guid Instance, Guid Run) key) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            var released = false;
            lock (Gate)
            {
                if (_disposed) return;
                _disposed = true;
                if (OpenRuns[key] == 1) released = OpenRuns.Remove(key);
                else OpenRuns[key]--;
            }
            if (released) ReadersReleased?.Invoke(key.Instance);
        }
    }
}
