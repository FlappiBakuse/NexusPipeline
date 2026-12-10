using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Scheduling;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;
using ExtensionManifest = NexusPipeline.Extensibility.Protocol.ExtensionManifest;

namespace NexusPipeline.Platform.Notifications;

[SupportedOSPlatform("windows")]
public sealed class NotificationRuntime : IAttemptTerminalObserver, IAsyncDisposable, IWorkNotificationPorts
{
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly ContractReader _contracts;
    private readonly InstanceLease _lease;
    private readonly ResourceLeaseManager _resources;
    private readonly ExecutionRunFinality _finality;
    private readonly ExecutionRecordProjection _records;
    private readonly NotificationDeliveryService _queue;
    private readonly NotificationSender _sender;
    private readonly TimeProvider _clock;
    private readonly ChangeSignal _wake = new();
    private readonly CancellationTokenSource _stopping = new();
    private Task? _worker;
    private int _disposed;

    internal Func<bool>? AutomaticAllowed { get; init; }
    public string? FailureCode { get; private set; }

    public NotificationRuntime(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, InstanceLease lease,
        ResourceLeaseManager resources, SecretFieldService secrets)
        : this(instance, database, contracts, lease, resources, secrets, NotificationWebhookEndpoints.Production, TimeProvider.System) { }

    internal NotificationRuntime(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, InstanceLease lease,
        ResourceLeaseManager resources, SecretFieldService secrets, NotificationWebhookEndpoints endpoints, TimeProvider clock)
    {
        lease.VerifyHeld(instance);
        _instance = instance;
        _database = database;
        _contracts = contracts;
        _lease = lease;
        _resources = resources;
        _clock = clock;
        _finality = new(instance, database, contracts);
        _records = new(instance, database, contracts, lease, _finality);
        _queue = new(database);
        _sender = new(instance, database, secrets, endpoints);
    }

    public void BindSchedules(PersistentScheduleService schedules) => schedules.BindNotificationPorts(this);

    public void InitializeStartup()
    {
        _lease.VerifyHeld(_instance);
        _queue.RecoverInterrupted(_clock.GetUtcNow());
    }

    public void OnCommitted(AttemptReceipt receipt)
    {
        _records.OnCommitted(receipt);
        if (AutomaticAllowed?.Invoke() != false)
        {
            try { EnqueueRun(receipt); }
            catch (NotificationConfigurationUnavailable) { Signal(); }
        }
        else Signal();
    }

    internal bool EnqueueRun(AttemptReceipt receipt)
    {
        var subject = "notification:run:" + receipt.Facts.RunId.ToString("D");
        var identity = Identity(Id(receipt.Facts.AttemptId, "execution"), subject, "notification.registration", receipt.Facts.AttemptId);
        using (var connection = _database.Open())
            if (OperationRows.ReadExisting(connection, null, identity) is not null) return false;
        var source = ExecutionNotificationSource.ReadActual(_instance, _database, _contracts, _finality, receipt);
        if (source is null) return false;
        return _database.Write((connection, transaction) =>
        {
            var now = _clock.GetUtcNow();
            if (!OperationRows.Accept(connection, transaction, identity, now).IsNew) return false;
            ExecutionNotificationSource.RequirePublishedRecord(connection, transaction, receipt);
            var config = NotificationConfigDocument.Read(connection, transaction);
            var enabled = config.Catalog().Tasks.Where(task => task.IsEnabled).ToDictionary(task => task.Id);
            var locale = HostSettingsRows.ReadCurrent(connection, transaction).Values.Locale;
            var image = NotificationAssets.ReadPublished(connection, transaction, receipt.Facts.RunId);
            foreach (var (route, ordinal) in source.Routes.Select((route, ordinal) => (route, ordinal)))
            {
                var (title, body) = NotificationText.Render(source, route, locale);
                foreach (var task in route.Selection.TaskIds.Select(id => enabled.GetValueOrDefault(id)).OfType<NotificationTaskDefinition>())
                    _queue.Enqueue(connection, transaction, Id(identity.OperationId, $"{ordinal}/{task.Id:D}"), identity.OperationId,
                        receipt.Facts.RunId, config, task, title, body, image, now);
            }
            DatabaseConnections.Execute(connection, transaction, "INSERT INTO operation_deduplication VALUES($0,$1,$2,NULL);",
                subject, identity.OperationId, identity.RequestDigest);
            Complete(connection, transaction, identity.OperationId);
            return true;
        }, durable: true);
    }

    public NotificationTestAcceptance EnqueueTaskTest(Guid operation, string subject,
        long expectedCatalogRevision, Guid taskId, long expectedTaskRevision)
    {
        if (taskId == Guid.Empty || expectedCatalogRevision < 1 || expectedTaskRevision < 1)
            throw new ArgumentException("notification_saved_test_invalid");
        var identity = Identity(operation, subject, "notification.saved-test", new { expectedCatalogRevision, taskId, expectedTaskRevision });
        return _lease.PublishExecution(() => _database.Write((connection, transaction) =>
        {
            var now = _clock.GetUtcNow();
            if (!OperationRows.Accept(connection, transaction, identity, now).IsNew) return new NotificationTestAcceptance(operation, taskId, false);
            var config = NotificationConfigDocument.Read(connection, transaction);
            var task = config.Catalog().Tasks.SingleOrDefault(item => item.Id == taskId);
            if (config.Revision != expectedCatalogRevision || task?.Revision != expectedTaskRevision)
                throw new NotificationTaskException("notification_revision_conflict");
            var delivery = Id(operation, taskId.ToString("D"));
            if (_lease.IsSimulation) _queue.RecordSimulationDelivery(connection, transaction, delivery, operation, null, task, now);
            else _queue.Enqueue(connection, transaction, delivery, operation, null, config, task, "NexusPipeline saved notification test",
                "NexusPipeline is testing this saved notification task. No execution result is changed.", null, now);
            DatabaseConnections.Execute(connection, transaction, "INSERT INTO notification_test_results VALUES($0,$1,$2);", operation, subject, delivery);
            Complete(connection, transaction, operation);
            return new NotificationTestAcceptance(operation, taskId, true);
        }, durable: true));
    }

    public NotificationTestResult? ReadTaskTestResult(Guid operationId, string subject) =>
        _queue.ReadTest(operationId, subject) is { } result ? result with { IsSimulated = _lease.IsSimulation } : null;

    internal static void RecordSimulatedRun(NexusStateDatabase database, SqliteConnection connection, SqliteTransaction transaction,
        AttemptReceipt receipt, IReadOnlyList<NotificationRoute> routes, DateTimeOffset now)
    {
        if (!routes.Any(route => !route.Selection.TaskIds.IsEmpty)) return;
        var enabled = NotificationConfigDocument.Read(connection, transaction).Catalog().Tasks.Where(task => task.IsEnabled)
            .ToDictionary(task => task.Id);
        var queue = new NotificationDeliveryService(database);
        var run = receipt.Facts.RunId;
        foreach (var (route, ordinal) in routes.Select((route, ordinal) => (route, ordinal)))
            foreach (var task in route.Selection.TaskIds.Select(id => enabled.GetValueOrDefault(id)).OfType<NotificationTaskDefinition>())
                queue.RecordSimulationDelivery(connection, transaction, Id(run, $"simulation/{ordinal}/{task.Id:D}"),
                    receipt.OperationId, run, task, now);
    }

    NotificationSubmissionPort IWorkNotificationPorts.CreateScheduled(ExtensionManifest manifest, ExtensionScope scope,
        Func<NotificationSubmission, WorkNotificationOrigin> bind) => CreatePort(manifest, scope, bind, "scheduled");

    NotificationSubmissionPort IWorkNotificationPorts.CreateManual(ExtensionManifest manifest, ExtensionScope scope,
        Func<NotificationSubmission, WorkNotificationOrigin> bind) => CreatePort(manifest, scope, bind, "manual");

    private NotificationSubmissionPort CreatePort(ExtensionManifest manifest, ExtensionScope scope,
        Func<NotificationSubmission, WorkNotificationOrigin> bind, string source)
    {
        var port = new WorkNotifications(this, bind, source);
        return new(manifest, scope, port, port, _contracts);
    }

    private sealed class WorkNotifications(NotificationRuntime runtime, Func<NotificationSubmission, WorkNotificationOrigin> bind,
        string source) : INotificationSubmissionAuthorization, INotificationSubmissionQueue
    {
        public void AssertAllowed(NotificationSubmission submission) => _ = bind(submission);

        public ValueTask<NotificationQueueAcceptance> AcceptAsync(NotificationSubmission submission, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var work = bind(submission);
            var id = submission.OperationId;
            var identity = Identity(id, submission.ExtensionId, "notification." + source, new
            {
                work.OperationId, submission.Title, submission.Body, submission.NotificationTaskIds
            });
            return new(work.Use(() => runtime._lease.PublishExecution(() => runtime._database.Write((connection, transaction) =>
            {
                cancellation.ThrowIfCancellationRequested();
                work.RequireCurrent(connection, transaction);
                var now = runtime._clock.GetUtcNow();
                if (!OperationRows.Accept(connection, transaction, identity, now).IsNew) return new NotificationQueueAcceptance(id, id, false);
                var config = NotificationConfigDocument.Read(connection, transaction);
                var selected = submission.NotificationTaskIds.ToHashSet();
                foreach (var task in config.Catalog().Tasks.Where(task => task.IsEnabled && selected.Contains(task.Id)))
                    runtime._queue.Enqueue(connection, transaction, Id(id, task.Id.ToString("D")), id, null, config, task,
                        submission.Title, submission.Body, null, now);
                Complete(connection, transaction, id);
                return new NotificationQueueAcceptance(id, id, true);
            }, durable: true))));
        }
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_worker is not null) throw new InvalidOperationException("notification_runtime_already_started");
        _worker = RunAsync(_stopping.Token);
    }

    private async Task RunAsync(CancellationToken cancellation)
    {
        await Task.Yield();
        _database.Committed += Signal;
        _database.AdmissionChanged += Signal;
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var changed = _wake.Observe();
                var released = _resources.ObserveRelease();
                DateTimeOffset? due = null;
                if (AutomaticAllowed?.Invoke() != false)
                {
                    try
                    {
                        var pass = await RunPassAsync(cancellation).ConfigureAwait(false);
                        if (pass.Progress) continue;
                        due = pass.Next;
                        FailureCode = null;
                    }
                    catch (NotificationConfigurationUnavailable) { due = null; }
                    catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6)
                    {
                        FailureCode = "notification_database_busy";
                        due = _clock.GetUtcNow().AddSeconds(1);
                    }
                }
                await ChangeSignal.WaitForAnyAsync([changed, released], due, _clock, cancellation).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or SqliteException or InvalidOperationException or System.Text.Json.JsonException)
        { FailureCode = "notification_runtime_failed"; }
        finally
        {
            _database.Committed -= Signal;
            _database.AdmissionChanged -= Signal;
        }
    }

    internal async Task<(bool Progress, DateTimeOffset? Next)> RunPassAsync(CancellationToken cancellation)
    {
        if (RegisterPending(cancellation)) return (true, null);
        var pending = _queue.Next();
        if (pending is not { } item || item.Due > _clock.GetUtcNow()) return (false, pending?.Due);
        using var root = _resources.TryAcquire(item.Id, NotificationSender.Claims).Lease;
        if (root is null) return (false, null);
        var delivery = _queue.Claim(item.Id, _clock.GetUtcNow());
        if (delivery is null) return (false, _queue.Next()?.Due);
        var outcome = await _sender.SendAsync(delivery, root, cancellation).ConfigureAwait(false);
        _queue.Finish(delivery, outcome, _clock.GetUtcNow());
        return (true, null);
    }

    private bool RegisterPending(CancellationToken cancellation)
    {
        var attempts = new List<Guid>();
        using (var connection = _database.Open())
        using (var command = DatabaseConnections.Command(connection, null, """
            SELECT r.attempt_id FROM run_records r JOIN attempt_receipts a ON a.attempt_id=r.attempt_id
            WHERE NOT EXISTS(SELECT 1 FROM operation_deduplication WHERE subject='notification:run:' || r.run_id)
            ORDER BY r.run_id LIMIT 32;
            """))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) attempts.Add(Guid.Parse(reader.GetString(0)));
        var completed = 0;
        foreach (var attempt in attempts)
        {
            cancellation.ThrowIfCancellationRequested();
            var receipt = new AttemptReceiptStore(_database).Read(attempt) ?? throw new IOException("notification_run_attempt_missing");
            if (EnqueueRun(receipt)) completed++;
        }
        return completed == 32;
    }

    private static OperationIdentity Identity(Guid id, string subject, string kind, object input) =>
        new(id, subject, Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(input, null))), kind);

    private static Guid Id(Guid source, string key) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"notification/{source:D}/{key}")).AsSpan(0, 16));

    private static void Complete(SqliteConnection connection, SqliteTransaction transaction, Guid operation) =>
        DatabaseConnections.Execute(connection, transaction, "UPDATE operations SET status='completed' WHERE operation_id=$0;", operation);

    private void Signal() => _wake.Pulse();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stopping.Cancel();
        if (_worker is not null) await _worker.ConfigureAwait(false);
        _stopping.Dispose();
    }
}
