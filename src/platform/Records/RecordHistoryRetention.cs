using System.Globalization;
using System.Runtime.Versioning;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Core.Scheduling;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Records;

internal sealed record RecordRetentionStatus(string? FailureCode, DateTimeOffset? FailedAtUtc, DateTimeOffset? RecoveredAtUtc);

[SupportedOSPlatform("windows")]
public sealed class RecordHistoryRetention
{
    private readonly NexusStateDatabase _database;
    private readonly RunRetentionService _retirement;
    private readonly TimeProvider _clock;
    private Guid? _after;
    private readonly Queue<Guid> _candidates = new(32);
    private DateTimeOffset _pageCutoff;
    private DateOnly? _nextSweep;
    private long _settingsRevision = -1;
    private long _observedMutation = -1;
    private readonly ChangeSignal _changed = new();
    private bool _continueSweep;
    private int _terminalWake;
    internal void OnRunEnded()
    {
        Interlocked.Exchange(ref _terminalWake, 1);
        _changed.Pulse();
    }
    private RecordRetentionStatus _status = new(null, null, null);
    internal RecordRetentionStatus Status => Volatile.Read(ref _status);
    public string? FailureCode => Status.FailureCode;

    public RecordHistoryRetention(NexusStateDatabase database, RunRetentionService retirement, TimeProvider? clock)
    { _database = database; _retirement = retirement; _clock = clock ?? TimeProvider.System; }

    public async Task RunAsync(CancellationToken stopping)
    {
        RunMediaRetention.ReadersReleased += MediaReleased;
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), _clock, stopping).ConfigureAwait(false);
            while (!stopping.IsCancellationRequested)
            {
                var changed = _changed.Observe();
                var persisted = _database.RetentionChanged.Observe();
                try { Tick(); }
                catch (Exception error) when (error is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or System.Text.Json.JsonException)
                { SetFailure("record_retention_reconciliation_required"); }
                if (_continueSweep) { await Task.Yield(); continue; }
                var zone = _clock.LocalTimeZone;
                var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), zone).DateTime);
                await ChangeSignal.WaitForAnyAsync([changed, persisted], ScheduleMinutePolicy.LocalDayStart(date.AddDays(1), zone),
                    _clock, stopping).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally { RunMediaRetention.ReadersReleased -= MediaReleased; }

        void MediaReleased(Guid instance)
        {
            if (instance == _database.InstanceId && FailureCode == "record_retirement_media_in_use") _changed.Pulse();
        }
    }

    internal void Tick()
    {
        if (!_continueSweep) _candidates.Clear();
        _continueSweep = false;
        if (Interlocked.Exchange(ref _terminalWake, 0) != 0)
        {
            _candidates.Clear();
            _nextSweep = null;
        }
        var now = _clock.GetUtcNow();
        var zone = _clock.LocalTimeZone;
        var localDate = TimeZoneInfo.ConvertTime(now, zone).Date;
        var today = DateOnly.FromDateTime(localDate);
        if (FailureCode is null && _nextSweep is { } nextDay && today < nextDay && _observedMutation == _database.CommitSequence) return;
        using (var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.operations WHERE operation_kind='execution.start' AND status='accepted') " +
                "OR EXISTS(SELECT 1 FROM main.notification_deliveries WHERE status IN ('Pending','Sending'));";
            if ((long)command.ExecuteScalar()! != 0) return;
        }
        var saved = new HostSettingsStore(_database).Read();
        _observedMutation = _database.CommitSequence;
        if (_settingsRevision != saved.Revision)
        { _settingsRevision = saved.Revision; _after = null; _nextSweep = null; _candidates.Clear(); }
        var cutoffDate = localDate.AddDays(1 - saved.Values.HistoryRetentionDays);
        var cutoff = new DateTimeOffset(cutoffDate, zone.GetUtcOffset(cutoffDate));
        if (_nextSweep is { } next && today < next) { SetFailure(null); return; }
        if (_pageCutoff != cutoff) _candidates.Clear();
        if (_candidates.Count == 0)
        {
            using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
            ReadPage(connection, _after, cutoff, _candidates);
            _pageCutoff = cutoff;
        }
        if (!_candidates.TryDequeue(out var run))
        { _after = null; _nextSweep = today.AddDays(1); SetFailure(null); return; }
        try
        {
            var summary = NexusPipeline.Platform.Execution.RunSummaryArchive.ReadIndexed(_retirement.Instance, run);
            if (summary is not null && summary.EndDate >= DateOnly.FromDateTime(cutoffDate))
            { _after = run; _continueSweep = true; SetFailure(null); return; }
            if (summary is null) throw new IOException("record_retirement_run_pending");
            if (!summary.RetiredMedia.Contains(RetirementContentKind.Logs))
                _retirement.RetireLogsPage(Guid.NewGuid(), "host:history-retention", run, "", 128);
            if (!summary.RetiredMedia.Contains(RetirementContentKind.Images))
                _retirement.RetireImagesPage(Guid.NewGuid(), "host:history-retention", run, "", 128);
            if (_retirement.RetireEmptyHistory(run, saved.Revision, now)) { _after = run; _continueSweep = true; }
            SetFailure(null);
        }
        catch (IOException error) when (error.Message is "record_retirement_admission_blocked" or "record_retirement_run_pending" or
            "record_retirement_notification_pending" or "record_retirement_recovery_pending" or "record_retirement_recovery_changed" or
            "record_retirement_settings_changed" or "record_retirement_media_in_use")
        { if (error.Message != "record_retirement_media_in_use") _after = run; SetFailure(error.Message); }
    }

    // Only candidate IDs survive the read. Admission, media and settings are checked for each retirement.
    internal static void ReadPage(Microsoft.Data.Sqlite.SqliteConnection connection, Guid? after,
        DateTimeOffset cutoff, Queue<Guid> candidates)
    {
        using var command = DatabaseConnections.Command(connection, null, """
            SELECT r.run_id FROM main.operations o INDEXED BY execution_start_retention_read
            JOIN main.run_records r ON r.run_id=o.execution_run_id
            WHERE o.operation_kind='execution.start' AND o.execution_attempt_ordinal=1
                AND r.history_retired_at_utc_ticks IS NULL AND r.run_id>$0
                AND julianday(o.created_at)<julianday($1) ORDER BY r.run_id LIMIT 32;
            """, after?.ToString("D") ?? "", cutoff.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        using var rows = command.ExecuteReader();
        while (rows.Read()) candidates.Enqueue(Guid.ParseExact(rows.GetString(0), "D"));
    }

    private void SetFailure(string? code)
    {
        var current = Status;
        if (current.FailureCode == code) return;
        var now = _clock.GetUtcNow();
        Volatile.Write(ref _status, code is null ? new(null, current.FailedAtUtc, now) : new(code, now, null));
    }
}
