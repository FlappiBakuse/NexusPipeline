using NexusPipeline.Platform.Maintenance;
using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class WriterBoundaryTests
{
    [Fact(DisplayName = "A Second Run Job Is Rejected While The Original Admission And Registered Job Remain Open")]
    public async Task RejectsSecondJobs()
    {
        await using var fixture = new RunWriterFixture(install: false);
        var jobs = ReadJobs(fixture);
        Assert.Equal(fixture.Session.Resources.Select(resource => resource.JournalId).Order(), jobs.Select(job => job.Journal).Order());
        Assert.Equal("writer_job_registration_unbound", Assert.Throws<IOException>(() => new RunWriterProcess(
            fixture.Base.Source.Instance, fixture.Base.Source.Database, new(), fixture.Base.Lease,
            fixture.Session.SessionId, ConfigurationRunFixture.Subject)).Message);
        Assert.Equal(jobs, ReadJobs(fixture));
        Assert.False(Current(fixture).IsWriterAdmissionClosed);
        var stopped = await fixture.StopAsync(); Assert.False(stopped.WasExecuted);
        Assert.Equal(0, Current(fixture).ClosedElapsedMilliseconds);
    }

    [Fact(DisplayName = "A Failed First Run Gate Write Freezes The Original Clock And Cannot Gain Eligibility By Waiting")]
    public async Task FreezesFailedStart()
    {
        await using var fixture = new RunWriterFixture(); await fixture.StartAsync();
        fixture.Base.Execute("CREATE TRIGGER main.fixture_fail_run_gate BEFORE UPDATE OF writer_gate ON configuration_run_sessions " +
            "WHEN NEW.writer_gate=1 BEGIN SELECT RAISE(ABORT,'fixture_failure'); END;");
        TimeSpan frozen;
        try
        {
            await Assert.ThrowsAsync<SqliteException>(() => fixture.Writer.StopAsync(TimeSpan.FromSeconds(10)));
            frozen = fixture.Writer.ElapsedSinceStart;
            Assert.InRange(frozen.TotalMilliseconds, 0, 14999);
            Assert.False(Current(fixture).IsWriterAdmissionClosed);
            Assert.Throws<IOException>(() => fixture.Writer.Start());
            await Task.Delay(TimeSpan.FromSeconds(15));
            Assert.Equal(frozen, fixture.Writer.ElapsedSinceStart);
        }
        finally { fixture.Base.Execute("DROP TRIGGER main.fixture_fail_run_gate;"); }
        var stopped = await fixture.StopAsync();
        Assert.Equal(frozen.Ticks / TimeSpan.TicksPerMillisecond, Current(fixture).ClosedElapsedMilliseconds);
        fixture.Seal(stopped);
        using (var sample = new RunProgressCapture(fixture.Base.Source.Instance, fixture.Base.Source.Database, new())
            .Read(Current(fixture), fixture.Writer, sealedOutput: true))
        {
            Assert.Equal(fixture.Session.Resources.Select(resource => resource.JournalId).Order(),
                sample.Items.Select(item => item.Resource.JournalId).Order());
            Assert.All(sample.Items, item => { Assert.Equal("configuration_sync_allowed", item.ReasonCode); Assert.NotNull(item.Candidate); });
        }
        fixture.Restore();
        foreach (var resource in fixture.Session.Resources)
            Assert.Equal(1, new ConfigurationRevisionStore(fixture.Base.Source.Instance, fixture.Base.Source.Database, new()).Read(resource.Address)!.Revision);
    }

    [Fact(DisplayName = "A Closed Run Duration Cannot Be Changed Without Rejecting Startup On A Diagnostic Copy")]
    public async Task RejectsChangedDuration()
    {
        await using var fixture = new RunWriterFixture(); await fixture.StartAsync();
        var stopped = await fixture.StopAsync(); fixture.Seal(stopped); fixture.Restore();
        var frozen = Current(fixture).ClosedElapsedMilliseconds!.Value;
        fixture.Base.Execute("UPDATE main.configuration_run_sessions SET closed_elapsed_milliseconds=closed_elapsed_milliseconds+1;");
        var path = fixture.Base.Source.Database.DatabasePath;
        Assert.Equal(frozen + 1, Current(fixture).ClosedElapsedMilliseconds);
        var before = RuntimeFingerprint.CaptureDatabaseFiles(path, DatabaseDomain.Configuration);
        Assert.Contains(before, member => member.StartsWith("configuration.db:", StringComparison.Ordinal));
        try
        {
            Assert.Equal("writer_job_closure_gate_unbound", Assert.Throws<IOException>(() => NexusStateDatabase.OpenExisting(fixture.Base.Source.Instance,
                Path.Combine(fixture.Base.Source.Root, "duration-diagnostic"), new JournalStartupAdmission(fixture.Base.Source.Instance, new(), null, null, null), null)).Message);
            Assert.Equal(before, RuntimeFingerprint.CaptureDatabaseFiles(path, DatabaseDomain.Configuration));
            Assert.Equal(frozen + 1, Current(fixture).ClosedElapsedMilliseconds);
        }
        finally { fixture.Base.Execute($"UPDATE main.configuration_run_sessions SET closed_elapsed_milliseconds={frozen};"); }
        fixture.Base.VerifyOriginal();
    }

    private static (Guid Journal, Guid Writer, string JobName, long Session)[] ReadJobs(RunWriterFixture fixture)
    {
        using var connection = DatabaseConnections.Open(fixture.Base.Source.Database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT journal_id,writer_id,job_name,session_id FROM main.journal_writer_jobs ORDER BY journal_id,writer_id,job_name;";
        using var rows = command.ExecuteReader();
        var jobs = new List<(Guid, Guid, string, long)>();
        while (rows.Read()) jobs.Add((Guid.Parse(rows.GetString(0)), Guid.Parse(rows.GetString(1)), rows.GetString(2), rows.GetInt64(3)));
        return jobs.ToArray();
    }

    private static NexusPipeline.Core.Configuration.ConfigurationRunStatus Current(RunWriterFixture fixture) =>
        new ConfigurationRunStore(fixture.Base.Source.Instance, fixture.Base.Source.Database, new())
            .Read(fixture.Session.SessionId, ConfigurationRunFixture.Subject)!;
}
