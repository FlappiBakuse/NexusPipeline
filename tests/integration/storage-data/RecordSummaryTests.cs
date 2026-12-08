using System.Globalization;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using NexusPipeline.Platform.Records;

namespace NexusPipeline.StorageTests;

public sealed class RecordSummaryTests
{
    [Fact(DisplayName = "History Summaries Enforce A 366 Day Window And Aggregate Timezone Days And Duration Quality Without Retired Runs")]
    public void SummarizesBoundedHistory()
    {
        var (database, store) = RecordStoreFixture.NewStore();
        var automation = Guid.NewGuid();
        var users = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var records = new[]
        {
            RecordStoreFixture.Record(700, automation) with
            { UserId = users[0], EndedAt = Utc(2026, 3, 1, 21, 30), DurationMilliseconds = 125 },
            RecordStoreFixture.Record(701, automation) with
            {
                UserId = users[1], EndedAt = Utc(2026, 3, 1, 22, 30), DurationMilliseconds = 500,
                DurationKind = RecordDurationKind.CheckpointLowerBound,
                EndTimeKind = EndTimeKind.ReconciledTerminalObservation,
                FinalAttempt = RecordStoreFixture.Record(701, automation).FinalAttempt with { Business = BusinessOutcome.Failed }
            },
            RecordStoreFixture.Record(702, automation) with
            {
                UserId = users[2], EndedAt = Utc(2026, 3, 2, 0, 30), DurationMilliseconds = 700,
                DurationKind = RecordDurationKind.CheckpointLowerBound,
                EndTimeKind = EndTimeKind.DeclinedRetryObservation,
                FinalAttempt = RecordStoreFixture.Record(702, automation).FinalAttempt with { Business = BusinessOutcome.Cancelled }
            },
            RecordStoreFixture.Record(703, automation) with
            {
                UserId = users[3], EndedAt = Utc(2026, 3, 2, 3, 0), DurationMilliseconds = null,
                DurationKind = RecordDurationKind.Unknown,
                EndTimeKind = EndTimeKind.ReconciledTerminalObservation,
                FinalAttempt = RecordStoreFixture.Record(703, automation).FinalAttempt with { Business = BusinessOutcome.Unverified }
            },
            RecordStoreFixture.Record(704, automation) with { UserId = users[4], EndedAt = Utc(2026, 3, 2, 11, 0) }
        };
        store.AppendCompleted(records);
        Retire(database, records[^1].FinalAttempt.RunId);

        var reader = new RecordSummaryReader(database, null);
        var from = Utc(2026, 3, 1);
        var until = Utc(2026, 3, 3);
        var summary = reader.Read(new RecordSummaryQuery(from, until, 120, default, default, default, default));

        Assert.Equal(new RecordTotals(4, 1, 1, 1, 1, 1, 125, 2, 1), summary.Totals);
        var daySummary = reader.ReadDays(new(from, until, 120, default, default, default, default));
        Assert.Equal(summary.Totals, daySummary.Totals);
        Assert.Equal(summary.Days, daySummary.Days);
        Assert.Equal(summary.Users, reader.ReadUsers(new(from, until, 120, default, default, default, default)).Users);
        var empty = reader.ReadDays(new(until, until.AddDays(1), -840, default, default, default, default));
        Assert.Empty(empty.Days);
        Assert.Equal(new RecordTotals(0, 0, 0, 0, 0, 0, 0, 0, 0), empty.Totals);
        Assert.Collection(summary.Days,
            day => { Assert.Equal("2026-03-02", day.Date); Assert.Equal(3, day.Totals.Runs); },
            day => { Assert.Equal("2026-03-01", day.Date); Assert.Equal(1, day.Totals.Runs); });
        Assert.Equal(records[0], reader.Read(records[0].FinalAttempt.RunId, default));
        Assert.Null(reader.Read(records[^1].FinalAttempt.RunId, default));

        var recent = reader.ReadDays(new(until.AddDays(-15), until, 120, default, default, default, default));
        Assert.Equal(summary.Days, recent.Days);
        Assert.Equal(4, reader.Read(new RecordSummaryQuery(from, from.AddDays(366), 0, default, default, default, default)).Totals.Runs);
        Assert.Throws<ArgumentException>(() => reader.Read(new RecordSummaryQuery(from, from.AddDays(366).AddTicks(1), 0, default, default, default, default)));
        var cancelled = RecordStoreFixture.Record(705, automation) with { EndedAt = from.AddHours(1),
            FinalAttempt = RecordStoreFixture.Record(705, automation).FinalAttempt with { Lifecycle = LifecycleOutcome.Cancelled } };
        store.AppendCompleted([cancelled]);
        var filtered = reader.Read(new RecordSummaryQuery(from, until, 0, Lifecycle: LifecycleOutcome.Cancelled, UserId: default, Business: default, AfterUserId: default));
        Assert.Equal(1, filtered.Totals.Runs);
        Assert.Equal(1, filtered.Totals.Succeeded);
        Assert.Equal(1, Assert.Single(filtered.Days).Totals.Runs);
        Assert.Equal(1, Assert.Single(filtered.Users).Totals.Runs);
        Assert.Equal(filtered.Totals, reader.ReadDays(new(from, until, 0, Lifecycle: LifecycleOutcome.Cancelled, UserId: default, Business: default, AfterUserId: default)).Totals);
        Assert.Equal(filtered.Users, reader.ReadUsers(new(from, until, 0, Lifecycle: LifecycleOutcome.Cancelled, UserId: default, Business: default, AfterUserId: default)).Users);
        Assert.Equal(0, reader.Read(new RecordSummaryQuery(from, until, 0, Business: BusinessOutcome.Failed,
            Lifecycle: LifecycleOutcome.Cancelled, UserId: default, AfterUserId: default)).Totals.Runs);
        Assert.Throws<ArgumentException>(() => reader.Read(new RecordSummaryQuery(from, until, 0, Lifecycle: LifecycleOutcome.Running, UserId: default, Business: default, AfterUserId: default)));
    }

    private static DateTimeOffset Utc(int year, int month, int day, int hour = 0, int minute = 0) =>
        new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    private static void Retire(NexusStateDatabase database, Guid runId)
    {
        using var connection = NexusPipeline.TestFixtures.DatabaseFixtureConnection.Open(new SqliteConnectionStringBuilder
            { DataSource = database.DatabasePath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE main.run_records SET history_retired_at_utc_ticks=$time WHERE run_id=$run;";
        command.Parameters.AddWithValue("$time", Utc(2026, 4, 1).UtcTicks);
        command.Parameters.AddWithValue("$run", runId.ToString("D"));
        Assert.Equal(1, command.ExecuteNonQuery());
    }
}
