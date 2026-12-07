using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Extensibility.Lifecycle;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Extensibility.Notifications;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Scheduling;
using NexusPipeline.Core.Media;
using NexusPipeline.Core.Desktop;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Extensibility.Secrets;
using NexusPipeline.Extensibility.Media;
using NexusPipeline.Extensibility.Scheduling;
using System.Text.Json;
using NexusPipeline.Extensibility.Compilation;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
public sealed class InstalledPortFactory
{
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly InstanceLease _lease;
    private readonly ResourceLeaseManager _resources;
    private readonly RecoveryIndex _recovery;
    private readonly ExtensionActivator _activator;
    private readonly ContractReader _contracts;
    private readonly InstalledPortDependencies _dependencies;

    public InstalledPortFactory(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ResourceLeaseManager resources, ExtensionActivator activator, ContractReader contracts, RecoveryIndex recovery,
        InstalledPortDependencies dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        lease.VerifyHeld(instance); lease.RequireExtensionActivator(activator, resources);
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot || !resources.UsesRecoveryIndex(recovery))
            throw new IOException("extension_port_factory_instance_unbound");
        dependencies.Scheduling?.RequireOwner(instance, database, lease, resources);
        dependencies.Secrets?.RequireOwner(instance, database, lease, resources);
        _instance = instance; _database = database; _lease = lease; _resources = resources; _recovery = recovery;
        _activator = activator; _contracts = contracts; _dependencies = dependencies;
        activator.BindPorts(this);
    }

    internal InstalledExtensionConsumption CreateConsumption(PreparedExtensionActivation source, ExtensionScope scope)
    {
        _lease.VerifyHeld(_instance); _lease.RequireExtensionActivator(_activator, _resources);
        source.RequirePortOwner(_instance, _database, _lease, scope);
        return new(_lease, _activator, _resources, scope, source.CaptureConsumptionFacts());
    }

    internal ExtensionActivationContext Create(PreparedExtensionActivation source, ExtensionScope scope,
        TreeReadLease.TreeBorrow files, out InstalledExtensionConsumption consumption)
    {
        _lease.VerifyHeld(_instance); _lease.RequireExtensionActivator(_activator, _resources);
        source.RequirePortOwner(_instance, _database, _lease, scope);
        var facts = source.CaptureConsumptionFacts();
        consumption = new InstalledExtensionConsumption(_lease, _activator, _resources, scope, facts);
        var manifest = source.ReadManifest();
        var unavailable = new UnavailableExtensionPorts();
        var schedules = _dependencies.Scheduling is null ? null :
            _dependencies.Scheduling.CreateSchedulePort(manifest, scope);
        var notifications = _dependencies.Scheduling is null ? null :
            new LazyNotificationPort(_dependencies.Scheduling, manifest, scope, consumption);
        var secrets = _dependencies.Secrets is null || _dependencies.SecretAuthorization is null ? null :
            new ExtensionSecretPort(manifest, scope, _dependencies.SecretAuthorization, _dependencies.Secrets, _contracts);
        var previews = _dependencies.MediaPreviews is null ? null :
            new MediaRegistrationPort(manifest, scope, _dependencies.MediaPreviews, _contracts);
        var screenshots = _dependencies.RunFrames is null || _dependencies.RunMediaAuthorization is null ? null :
            new RunScreenshotPort(manifest, scope, _dependencies.RunFrames, _dependencies.RunMediaAuthorization, _contracts);
        var effects = _dependencies.Scheduling is null || secrets is null ? null : new InstalledWorkEffects(_instance, _database, _contracts, _resources,
            consumption, _dependencies.Scheduling, secrets, _dependencies.Secrets!, manifest.ExtensionId,
            manifest.Capabilities.Contains("schedule.register", StringComparer.Ordinal));
        return new(
            schedules is null ? unavailable : new InstalledSchedulePort(source, consumption, schedules, _dependencies.Scheduling!, scope),
            secrets is null ? unavailable : new InstalledSecretPort(consumption, secrets),
            notifications is null || _lease.IsSimulation ? unavailable : new InstalledNotificationPort(consumption, notifications),
            previews is null ? unavailable : new InstalledMediaPort(source, consumption, previews),
            screenshots is null ? unavailable : new InstalledScreenshotPort(consumption, screenshots),
            source.CaptureAssets(scope, consumption, files),
            new InstalledRuntimeOutputs(_instance, source, scope, consumption),
            new InstalledDocumentPort(_database, _resources, consumption, manifest.ExtensionId,
                manifest.Permissions.FileAccess?.Contains("instance-data", StringComparer.Ordinal) == true),
            _dependencies.CreateHttpClient is null ? null : new InstalledHttpPort(consumption, scope, manifest, _dependencies.CreateHttpClient),
            new InstalledImagePort(_database, _resources, consumption, manifest.ExtensionId,
                manifest.Permissions.FileAccess?.Contains("instance-data", StringComparer.Ordinal) == true),
            new InstalledDesktopPort(consumption, _dependencies.Desktop, _dependencies.NativeClients, _dependencies.BrowserLogins, scope, manifest),
            new InstalledActivationPort(consumption, scope, source.Root.WhenReleased,
                () => facts.PublishCurrent(_resources, _recovery)),
            secrets is null ? null : new InstalledSecretDocuments(consumption,
                new SecretDocumentService(_instance, _database, _lease, _resources, _recovery, _contracts,
                    secretService: _dependencies.Secrets, observer: null), secrets, manifest.ExtensionId,
                manifest.Permissions.FileAccess?.Contains("instance-data", StringComparer.Ordinal) == true, effects),
            new InstalledNotificationTargets(consumption,
                new NotificationCatalogService(_instance, _database, _lease, _resources, _recovery, _contracts, null),
                manifest.Capabilities.Contains("notification.submit", StringComparer.Ordinal)),
            _dependencies.Scheduling is null ? null : new InstalledWorkTasks(consumption, _dependencies.Scheduling, scope, _lease,
                manifest.Capabilities.Contains("schedule.register", StringComparer.Ordinal)),
            effects, new InstalledCompilerPort(source, consumption, scope, _activator.Compilers, manifest),
            new InstalledEmulatorPort(source, consumption, scope, _activator.Emulators, manifest));
    }

}

[SupportedOSPlatform("windows")]
internal sealed class InstalledNotificationPort(InstalledExtensionConsumption consumption, INotificationSubmissionPort inner)
    : INotificationSubmissionPort
{
    public async ValueTask<NotificationAcceptance> SubmitAsync(NotificationSubmission submission, CancellationToken cancellationToken)
    {
        using var use = consumption.Begin();
        return await inner.SubmitAsync(submission, cancellationToken).ConfigureAwait(false);
    }
}

[SupportedOSPlatform("windows")]
internal sealed class LazyNotificationPort(PersistentScheduleService schedules, ExtensionManifest manifest,
    ExtensionScope scope, InstalledExtensionConsumption consumption) : INotificationSubmissionPort
{
    public ValueTask<NotificationAcceptance> SubmitAsync(NotificationSubmission submission, CancellationToken cancellationToken)
        => (consumption.Work is PreparedManualCallback manual ? schedules.CreateManualNotifications(manifest, scope, manual) :
            schedules.CreateNotificationPort(manifest, scope)).SubmitAsync(submission, cancellationToken);
}

[SupportedOSPlatform("windows")]
internal sealed class InstalledNotificationTargets(InstalledExtensionConsumption consumption, NotificationCatalogService catalog, bool allowed)
    : INotificationTargets
{
    public async ValueTask<NotificationTargets> ReadAsync(CancellationToken cancellationToken)
    {
        if (!allowed) throw new UnauthorizedAccessException("notification_submit_capability_required");
        using var use = await consumption.BeginAsync(cancellationToken).ConfigureAwait(false);
        var current = catalog.ReadTargets();
        var result = new NotificationTargets(current.Revision, Array.AsReadOnly(current.Tasks.Select(task =>
            new NotificationTargetInfo(task.TaskId, task.Revision, task.Name, task.IsEnabled, task.IsConfigured, task.Kind.ToString().ToLowerInvariant())).ToArray()));
        use.RequireCurrent(); cancellationToken.ThrowIfCancellationRequested(); return result;
    }
}

// Missing runtime dependencies stay unavailable.
public sealed record InstalledPortDependencies(PersistentScheduleService? Scheduling,
    SecretFieldService? Secrets, ISecretAccessPolicy? SecretAuthorization, MediaPreviewRegistry? MediaPreviews,
    IMediaFrameSource? RunFrames, IRunMediaAuthorization? RunMediaAuthorization, Func<HttpClient>? CreateHttpClient,
    DesktopPresence? Desktop, NativeClientSessions? NativeClients, BrowserLoginSessions? BrowserLogins);

[SupportedOSPlatform("windows")]
internal sealed class InstalledSecretPort(InstalledExtensionConsumption consumption, IExtensionSecretPort inner) : IExtensionSecretPort
{
    public async ValueTask<SecretFieldState> GetStateAsync(Guid subjectId, string field, CancellationToken cancellationToken)
    {
        using var use = consumption.Begin();
        var value = await inner.GetStateAsync(subjectId, field, cancellationToken).ConfigureAwait(false);
        use.RequireCurrent(); return value;
    }

    public async ValueTask<SecretFieldState> ApplyAsync(Guid operationId, Guid subjectId, string field, long expectedRevision,
        SecretChange change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        using (change)
        {
            using var use = consumption.Begin();
            return await inner.ApplyAsync(operationId, subjectId, field, expectedRevision, change, cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask<SecretDraft> ReadAsync(Guid subjectId, string field, CancellationToken cancellationToken)
    {
        using var use = consumption.Begin();
        var value = await inner.ReadAsync(subjectId, field, cancellationToken).ConfigureAwait(false);
        try { use.RequireCurrent(); return value; }
        catch { value.Dispose(); throw; }
    }

    public async ValueTask<(SecretDraft? Content, Guid? SecretId, long Revision)> ReadVersionedAsync(
        Guid subjectId, string field, CancellationToken cancellationToken)
    {
        using var use = consumption.Begin();
        var value = await inner.ReadVersionedAsync(subjectId, field, cancellationToken).ConfigureAwait(false);
        try { use.RequireCurrent(); return value; }
        catch { value.Content?.Dispose(); throw; }
    }
}

internal sealed class UnavailableExtensionPorts : IScheduleRegistrationPort, IExtensionSecretPort,
    INotificationSubmissionPort, IMediaPreviewRegistrationPort, IRunScreenshotPort
{
    public ValueTask RegisterAsync(string providerId, IScheduledWorkHandler handler, CancellationToken cancellationToken)
        => throw Unavailable();
    public ValueTask RegisterAsync(string providerId, IMediaFrameProvider provider, CancellationToken cancellationToken)
        => throw Unavailable();
    public ValueTask<SecretFieldState> GetStateAsync(Guid subjectId, string field, CancellationToken cancellationToken)
        => throw Unavailable();
    public ValueTask<SecretDraft> ReadAsync(Guid subjectId, string field, CancellationToken cancellationToken)
        => throw Unavailable();
    public ValueTask<(SecretDraft? Content, Guid? SecretId, long Revision)> ReadVersionedAsync(
        Guid subjectId, string field, CancellationToken cancellationToken) => throw Unavailable();
    public ValueTask<SecretFieldState> ApplyAsync(Guid operationId, Guid subjectId, string field, long expectedRevision,
        SecretChange change, CancellationToken cancellationToken)
    { change?.Dispose(); throw Unavailable(); }
    public ValueTask<NotificationAcceptance> SubmitAsync(NotificationSubmission submission, CancellationToken cancellationToken)
        => throw Unavailable();
    public ValueTask<MediaFrameContent> CaptureAsync(MediaCapture request, CancellationToken cancellationToken)
        => throw Unavailable();
    private static IOException Unavailable() => new("extension_port_dependency_unavailable");
}

[SupportedOSPlatform("windows")]
internal sealed class InstalledCompilerPort(PreparedExtensionActivation source, InstalledExtensionConsumption consumption,
    ExtensionScope scope, ProjectCompilerRegistry registry, ExtensionManifest manifest) : ICompilerRegistration
{
    public async ValueTask RegisterAsync(string compilerId, IProjectCompiler compiler, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(compiler); cancellationToken.ThrowIfCancellationRequested(); source.RequireBeforeCallback();
        ProjectCompilerRegistry.RequireId(compilerId);
        if (!manifest.Capabilities.Contains("source.compile", StringComparer.Ordinal) ||
            manifest.Managed?.Compilers?.Contains(compilerId, StringComparer.Ordinal) != true ||
            manifest.Permissions.FileAccess?.Contains("selected-script-root", StringComparer.Ordinal) != true)
            throw new UnauthorizedAccessException("compiler_not_declared");
        var registration = registry.Register(scope, compilerId, new Compiler(consumption, compiler));
        await scope.OwnAsync(registration).ConfigureAwait(false); source.RequireBeforeCallback();
    }

    private sealed class Compiler(InstalledExtensionConsumption consumption, IProjectCompiler inner) : IProjectCompiler
    {
        public async ValueTask<JsonElement> DiscoverAsync(ISelectedSource source, JsonElement selection, CancellationToken cancellationToken)
        {
            using var use = await consumption.BeginAsync(cancellationToken).ConfigureAwait(false);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, consumption.CallbackLifetime);
            var result = await inner.DiscoverAsync(source, selection, lifetime.Token).ConfigureAwait(false);
            use.RequireCurrent(); cancellationToken.ThrowIfCancellationRequested(); return result.Clone();
        }

        public async ValueTask<CompilationResult> CompileAsync(ISelectedSource source, JsonElement selection, CancellationToken cancellationToken)
        {
            using var use = await consumption.BeginAsync(cancellationToken).ConfigureAwait(false);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, consumption.CallbackLifetime);
            var result = await inner.CompileAsync(source, selection, lifetime.Token).ConfigureAwait(false);
            use.RequireCurrent(); cancellationToken.ThrowIfCancellationRequested(); return result;
        }
    }
}
