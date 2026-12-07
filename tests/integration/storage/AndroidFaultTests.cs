using System.Runtime.Versioning;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class AndroidFaultTests
{
    [Theory(DisplayName = "Accepted Source Cancellation Or A Suspended Root Observer Failure Never Resumes The Generic Capture Tool")]
    [InlineData("sourceCancel")]
    [InlineData("rootFailure")]
    public async Task RejectsCancelledSources(string boundary)
    {
        var fixture = new AndroidRuntimeFixture(forceClose: false, capture: true, captureMode: "rgba");
        var reached = false;
        var observer = new CaptureObserver(point =>
        {
            if (boundary == "sourceCancel" && point == TargetPersistencePoint.CaptureSourcePublished)
            { reached = true; fixture.Cancel(); }
            if (boundary == "rootFailure" && point == TargetPersistencePoint.CaptureRootPublished)
            { reached = true; throw new IOException("fixture_capture_before_resume"); }
        });
        await fixture.ExecuteAsync(async () =>
        {
            var source = fixture.Source;
            var accepted = fixture.Base.Take(fixture.Accepted.Acceptance.OperationId);
            var session = new AttemptRuntimeSession(source.Instance, source.Database, new(), source.Lease,
                fixture.Base.Resources, fixture.Base.Index, accepted, observer, null, null, null, null, null);
            Exception? original = null;
            try
            {
                var receipt = await new ExecutionAttemptCoordinator().RunAsync(session, CancellationToken.None);
                Assert.True(reached);
                Assert.Equal(boundary == "sourceCancel" ? LifecycleOutcome.Cancelled : LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
                var saved = AndroidCaptureTests.ReadCapture(fixture);
                Assert.Equal("unavailable", saved.Result!.Outcome); Assert.Null(saved.Result.Png); Assert.Null(saved.Result.Image);
                Assert.NotNull(saved.Result.HelperStopped); Assert.NotNull(saved.Parent);
                Assert.All(saved.Result.HelperStopped!.AllFamily, member =>
                {
                    Assert.Contains(member, saved.Parent!.Family);
                    Assert.Equal(WriterState.Stopped, WriterStopEvidence.ObserveProcess(member));
                });
                if (boundary == "sourceCancel") Assert.Null(saved.Root);
                else Assert.NotNull(saved.Root);
                Assert.False(File.Exists(Path.Combine(fixture.Directory, "fixture-screenshot.png")));
                foreach (var path in Directory.GetFiles(Path.Combine(fixture.Directory, "observed"), "*.json"))
                {
                    using var row = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
                    Assert.DoesNotContain(row.RootElement.GetProperty("arguments").EnumerateArray(), value => value.GetString() == "exec-out");
                }
                fixture.VerifyOriginal();
            }
            catch (Exception error) { original = error; }
            try
            {
                if (!session.IsTerminal) await session.QuarantineFailureAsync();
                session.Dispose();
            }
            catch (Exception cleanup)
            {
                if (original is not null) throw new AggregateException(original, cleanup);
                throw;
            }
            if (original is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(original).Throw();
        });
    }

    private sealed class CaptureObserver(Action<TargetPersistencePoint> action) : ITargetPersistenceObserver
    {
        public void Reached(TargetPersistencePoint point, ExecutionTargetBinding binding) { }
        public void Reached(TargetPersistencePoint point, ExecutionCaptureBinding binding) => action(point);
    }
}
