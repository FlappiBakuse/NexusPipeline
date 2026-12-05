using System.Globalization;
using System.Runtime.Versioning;
using NexusPipeline.Platform.Notifications;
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
        _continueSweep = false;
        if (Interlocked.Exchange(ref _terminalWake, 0) != 0) _nextSweep = null;
        var now = _clock.GetUtcNow();
        var zone = _clock.LocalTimeZone;
        var localDate = TimeZoneInfo.ConvertTime(now, zone).Date;
        var today = DateOnly.FromDateTime(localDate);
        if (FailureCode is null && _nextSweep is { } nextDay && today < nextDay && _observedMutation == _database.CommitSequence) return;
        using (var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.operations WHERE operation_kind='execution.start' AND status='accepted') " +
                "OR EXISTS(SELECT 1 FROM main.notification_deliveries WHERE state IN ('Pending','Sending')) " +
                "OR EXISTS(SELECT 1 FROM main.notification_receipt_progress WHERE next_ordinal<route_count);";
            if ((long)command.ExecuteScalar()! != 0) return;
        }
        var saved = new HostSettingsStore(_database).Read();
        _observedMutation = _database.CommitSequence;
        if (_settingsRevision != saved.Revision)
        { _settingsRevision = saved.Revision; _after = null; _nextSweep = null; }
        var cutoffDate = localDate.AddDays(1 - saved.Values.HistoryRetentionDays);
        var cutoff = new DateTimeOffset(cutoffDate, zone.GetUtcOffset(cutoffDate));
        if (_nextSweep is { } next && today < next) { SetFailure(null); return; }
        Guid? run;
        using (var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT r.run_id FROM main.operations o INDEXED BY execution_start_retention_read " +
                "JOIN main.execution_start_sources s ON s.operation_id=o.operation_id AND s.attempt_ordinal=1 " +
                "JOIN main.run_records r ON r.run_id=s.run_id WHERE o.operation_kind='execution.start' AND r.history_retired_at_utc_ticks IS NULL AND r.run_id>$after " +
                "AND julianday(o.created_at)<julianday($cutoff) ORDER BY r.run_id LIMIT 1;";
            command.Parameters.AddWithValue("$after", _after?.ToString("D") ?? "");
            command.Parameters.AddWithValue("$cutoff", cutoff.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            run = command.ExecuteScalar() is string id ? Guid.ParseExact(id, "D") : null;
        }
        if (run is null)
        { _after = null; _nextSweep = DateOnly.FromDateTime(localDate).AddDays(1); SetFailure(null); return; }
        try
        {
            var summary = NexusPipeline.Platform.Execution.RunSummaryArchive.ReadIndexed(_retirement.Instance, run.Value);
            if (summary is not null && summary.EndDate >= DateOnly.FromDateTime(cutoffDate))
            { _after = run; _continueSweep = true; SetFailure(null); return; }
            if (summary is null) throw new IOException("record_retirement_run_pending");
            if (!summary.RetiredMedia.Contains(RetirementContentKind.Logs))
                _retirement.RetireLogsPage(Guid.NewGuid(), "host:history-retention", run.Value, "", 128);
            if (!summary.RetiredMedia.Contains(RetirementContentKind.Images))
                _retirement.RetireImagesPage(Guid.NewGuid(), "host:history-retention", run.Value, "", 128);
            if (_retirement.RetireEmptyHistory(run.Value, saved.Revision, now)) { _after = run; _continueSweep = true; }
            SetFailure(null);
        }
        catch (IOException error) when (error.Message is "record_retirement_admission_blocked" or "record_retirement_run_pending" or
            "record_retirement_notification_pending" or "record_retirement_recovery_pending" or "record_retirement_recovery_changed" or
            "record_retirement_settings_changed" or "record_retirement_media_in_use")
        { if (error.Message != "record_retirement_media_in_use") _after = run; SetFailure(error.Message); }
    }

    private void SetFailure(string? code)
    {
        var current = Status;
        if (current.FailureCode == code) return;
        var now = _clock.GetUtcNow();
        Volatile.Write(ref _status, code is null ? new(null, current.FailedAtUtc, now) : new(code, now, null));
    }
}
