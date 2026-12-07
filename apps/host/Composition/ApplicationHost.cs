using NexusPipeline.Host.Control.Http;
using System.Net;
using System.Runtime.Versioning;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage.Recovery;
using System.Text.Json;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Networking;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Host.Lifecycle;
using NexusPipeline.Host.Desktop;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Execution.Judgement;
using NexusPipeline.Platform.Settings;

namespace NexusPipeline.Host.Composition;

internal sealed class InitialExtensionStartup(bool pending)
{
    private int _pending = pending ? 1 : 0;
    internal bool Pending => Volatile.Read(ref _pending) != 0;

    internal event Action? Changed;
    internal void Complete()
    {
        if (Interlocked.Exchange(ref _pending, 0) != 0) Changed?.Invoke();
    }

    internal Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        if (!Pending || HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) ||
            HttpMethods.IsOptions(request.Method) || IsFrontendSession(request)) return next(context);
        return ControlErrors.Result(503, "initial_extensions_pending", default).ExecuteAsync(context);
    }

    private static bool IsFrontendSession(HttpRequest request) => HttpMethods.IsPost(request.Method) &&
        (request.Path.Equals("/control/v1/extensions/clients") || request.Path.Equals("/control/v1/extensions/clients/retire") ||
         request.Path.Equals("/control/v1/desktop/frontend/bind") || request.Path.Equals("/control/v1/desktop/frontend/retire"));
}

internal static class ApplicationHost
{
    [SupportedOSPlatform("windows")]
    internal static async Task<int> RunCoreAsync(int? requestedPort, int? nativeClientProcessId,
        InstanceLease startupLease, NexusPipeline.Platform.Processes.MaintenanceStartupOrigin? maintenanceOrigin,
        UpdateWindowIntent? resumeWindow, (string Directory, ExtensionStoreChannel Channel)? installationBundle,
        bool showStartupProgress, StartupProgress? startup, HostServiceRestart serviceRestart,
        DebugRuntimeCoordinator debugStorage, DebugSessionState debugSession, bool launchDesktop)
    {
        using var externalNativeBinding = nativeClientProcessId is { } nativePid ? new NativeClientBinding(nativePid) : null;
        var contracts = new ContractReader();
        var instanceLease = startupLease;
        var instance = instanceLease.Instance;
        var simulation = debugSession.IsSimulation;
        instanceLease.VerifyHeld(instance);
        var payloadRoots = new PayloadApplyRoots(PhysicalPathPolicy.RuntimeApplicationDirectory(),
            Path.Combine(instance.RuntimeRoot, "extensions"));
#if NEXUS_FAST_BUILD
        _ = FastExtensionPayloads.ForApplication(payloadRoots.HostPayloadRoot, contracts, required: true);
#endif
        var progress = serviceRestart.Previous is null ? startup : null;
        var runtime = RuntimeReadiness.Verify(instance, contracts, instanceLease, payloadRoots,
            stage => progress?.Advance(stage));
        using var configuration = new RuntimeConfigStore(instance, true, null);
        var storageAdmission = new StorageAdmission(configuration, runtime.Database, simulation);
        if (!NexusPipeline.Platform.Extensions.ExtensionInstalledRows.ReadIds(runtime.Database, false).Any())
            Directory.CreateDirectory(PhysicalPathPolicy.NormalizeWithoutLinks(payloadRoots.ExtensionPayloadRoot));
        var lifecycle = new HostLifecycle(runtime.Recovery, TimeProvider.System);
        var resources = new ResourceLeaseManager(lifecycle);
        progress?.Advance(StartupStage.LoadingSettings);
        var startupConfig = configuration.Read(true);
        var savedStartup = startupConfig.Settings ?? HostSettings.Default;
        var controlStartup = startupConfig.SettingsInvalid ? HostSettings.Default.Service : savedStartup.Service;
#if NEXUS_FAST_BUILD
        if (simulation)
            controlStartup = controlStartup with { AllowRemoteAccess = false, McpEnabled = false, McpWriteEnabled = false };
#endif
        var port = requestedPort ?? controlStartup.WebPort;
        int? mcpPort = controlStartup.McpEnabled ? controlStartup.McpPort : null;
        if (port != 0 && port == mcpPort) throw new ArgumentException("control_listener_ports_conflict");
        if (startupConfig.SettingsInvalid) serviceRestart.Previous?.Listener.Dispose();
        using var listener = new ControlListener(controlStartup.AllowRemoteAccess ? IPAddress.Any : IPAddress.Loopback,
            port, mcpPort, startupConfig.SettingsInvalid ? null : serviceRestart.Previous?.Listener);
        port = listener.Port;
        var windowIntent = startup?.Intent ?? resumeWindow;
        using var headlessSigner = startup is null ? new NexusPipeline.Platform.Security.DesktopResponseSigner() : null;
        var desktopSigner = startup?.Signer ?? headlessSigner!;
        var ownedDesktop = startup?.Desktop;
        var nativeBinding = ownedDesktop?.Binding ?? externalNativeBinding;
        progress?.Advance(StartupStage.RestoringExecution);
        if (!simulation)
            using (StartupProfile.Begin("execution.reconcile", null))
                new RecoveryCompletionService(instance, runtime.Database, contracts, instanceLease, resources, runtime.Recovery).ReconcilePending();
        if (!simulation && maintenanceOrigin is null && serviceRestart.Previous is null &&
            runtime.Recovery.Current is { IsReady: true, Isolations.Count: 0, ResourceHolds.Count: 0 })
            using (StartupProfile.Begin("storage.payload_reclamation", null))
                NexusPipeline.Platform.Storage.Sqlite.RuntimePayloadReclamation.AfterRecovery(instance, runtime.Database, instanceLease);
        var providers = new ExecutionProviderRegistry();
        if (!simulation)
            using (StartupProfile.Begin("providers.restore", null))
                providers.RestoreSavedReferences(instance, runtime.Database, contracts, instanceLease, resources);
        var secretService = new SecretFieldService(instance, runtime.Database, instanceLease, resources, runtime.Recovery, contracts);
        var secrets = new SecretsControl(secretService, instance.InstanceId);
        var settingsService = HostStartupSettings.Create(instance, runtime.Database, instanceLease, resources, runtime.Recovery,
            configuration, new(savedStartup.Desktop.Mode, controlStartup, savedStartup.Updates.PluginSource, default));
        var updateNetwork = new ExtensionStoreNetwork(instance, runtime.Database, instanceLease, resources,
            () => settingsService.Read().Effective.Proxy, secretService);
        await using var updates = new Platform.Maintenance.HostUpdateService(instance, runtime.Database, instanceLease,
            resources, contracts, payloadRoots,
            Platform.Maintenance.UpdateReleaseTrust.Configured(), updateNetwork.CreateClient,
            () => settingsService.Read().Effective.Updates.SourceUrl);
        await using var extensions = new ExtensionRuntimeLifecycle(instance, runtime.Database, instanceLease, contracts,
            payloadRoots,
            resources, runtime.Recovery, providers, ExtensionReleaseTrust.Configured());
        await using var packages = new ExtensionPackageService(instance, runtime.Database, instanceLease, contracts,
            payloadRoots,
            resources, runtime.Recovery, extensions, () => settingsService.Read().Effective.Proxy, secretService);
        var operations = new OperationQueryService(instance, instanceLease, runtime.Database);
        progress?.Advance(StartupStage.PreparingServices);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = payloadRoots.HostPayloadRoot });
        await using var services = new ExecutionRuntimeServices(instance, runtime.Database, contracts, instanceLease, resources,
            lifecycle, runtime.Recovery, providers, secretService, nativeBinding, runtime.Notifications,
            storageAdmission.AllowsAutomation, storageAdmission.AllowsNotifications);
        var extensionSecrets = new SecretAccessPolicy(instance, runtime.Database, instanceLease, resources);
        var desktopPresence = new NexusPipeline.Core.Desktop.DesktopPresence();
        using var nativeClients = new NexusPipeline.Core.Desktop.NativeClientSessions(instance.InstanceId);
        await using var browserLogins = new NexusPipeline.Core.Desktop.BrowserLoginSessions(null);
        extensions.ConfigurePorts(simulation
            ? new(services.Scheduling, secretService, extensionSecrets, null, null, null, DebugOfflineHttp.Create, null, null, null)
            : new(services.Scheduling, secretService, extensionSecrets, services.LiveMedia.Previews,
                services.LiveMedia, services.LiveMedia, updateNetwork.CreateClient, desktopPresence, nativeClients, browserLogins));
        var taskAdapters = extensions.CreateAdapterService(extensionSecrets);
        var projectCompilation = new ProjectCompilationService(instance, runtime.Database, instanceLease, resources, contracts, payloadRoots, extensions.Activator,
            new NexusPipeline.Platform.Security.SecretDocumentService(instance, runtime.Database, instanceLease, resources,
                runtime.Recovery, contracts, secretService: secretService, observer: null));
        await using var projectPreviews = new ProjectPreviewService(instance, runtime.Database, instanceLease, resources, contracts, payloadRoots, extensions.Activator, null);
        services.Admission.ConfigureTaskAdapters(taskAdapters); services.Consumer.ConfigureTaskAdapters(taskAdapters);
        using var emulators = new NexusPipeline.Platform.Emulation.EmulatorTargetService(instance, runtime.Database, contracts,
            instanceLease, resources, payloadRoots, extensions.Activator, null, null, null);
        services.Admission.ConfigureEmulators(emulators);
        builder.Services.AddSingleton<ITaskAdapterPort>(taskAdapters);
        var execution = services.Consumer;
        var configurationValues = new NexusPipeline.Host.Control.Configuration.ConfigurationValueUseCases(
            new ValueService(instance, runtime.Database, contracts, instanceLease, resources));
        var importService = new ConfigurationImportService(instance, runtime.Database, contracts, instanceLease, resources, providers: providers, observer: null);
        var configurationImports = new NexusPipeline.Host.Control.Configuration.ImportUseCases(importService, contracts,
            new BindingSourceImport(runtime.Database, new ScriptSourceService(instance, runtime.Database, instanceLease, resources,
                contracts, payloadRoots, extensions.Activator), importService));
        var executionControlUseCases = new NexusPipeline.Host.Control.Execution.ExecutionUseCases(services.Admission,
            new ExecutionControlService(instance, runtime.Database, contracts, instanceLease, services.Admission, services.Retry, services.Consumer),
            services.Authorization);
        var definitions = new AutomationDefinitionService(instance, contracts, runtime.Database, instanceLease, resources, runtime.Recovery, payloadRoots);
        var running = new DebugRunningProjection(definitions.Read);
        builder.Services.AddSingleton(definitions);
        var automationControl = new NexusPipeline.Host.Control.Automation.AutomationUseCases(definitions, new AutomationBundleCodec(contracts));
        var automationImports = new AutomationImportService(instance, contracts, runtime.Database, instanceLease, resources, runtime.Recovery, payloadRoots);
        builder.Services.AddSingleton(automationImports);
        builder.Services.AddSingleton(services.Admission);
        builder.Services.AddSingleton(execution);
        builder.Services.AddSingleton<IExtensionRuntimeLifecycle>(extensions);
        builder.Services.AddSingleton<IExtensionPackages>(packages);
        builder.Services.AddSingleton<IOperationQueries>(operations);
        var extensionOperations = new ExtensionQueryService(instance, instanceLease, runtime.Database, contracts,
            payloadRoots);
        builder.Services.AddSingleton<IExtensionOperationQueries>(extensionOperations);
        builder.Services.AddSingleton(new ConfigurationRevisionService(instance, runtime.Database, contracts, instanceLease, resources));
        builder.Services.AddSingleton(new ConfigurationBatchService(instance, runtime.Database, contracts, instanceLease, resources, null));
        builder.Services.AddSingleton(new ConfigurationPatchService(instance, runtime.Database, contracts, instanceLease, resources));
        builder.Services.AddSingleton(new PatchBatchService(instance, runtime.Database, contracts, instanceLease, resources, null));
        builder.Services.AddSingleton(new EditCompletionService(instance, runtime.Database, contracts, instanceLease, resources, runtime.Recovery));
        builder.Services.AddSingleton(new ConfigurationRunPreparation(instance, runtime.Database, contracts, instanceLease, resources));
        builder.Services.AddSingleton(new RunCompletionService(instance, runtime.Database, contracts, instanceLease, resources, runtime.Recovery, null));
        using var configurationEdits = new ConfigurationEditController(instance, runtime.Database, contracts, instanceLease, resources, runtime.Recovery, activator: extensions.Activator, observer: null);
        builder.Services.AddSingleton(configurationEdits);
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Logging.AddFilter((category, level) =>
        {
            var minimum = settingsService.EffectiveLogLevel switch
            {
                NexusPipeline.Core.Settings.HostLogLevel.Debug => LogLevel.Debug,
                NexusPipeline.Core.Settings.HostLogLevel.Info => LogLevel.Information,
                NexusPipeline.Core.Settings.HostLogLevel.Warning => LogLevel.Warning,
                NexusPipeline.Core.Settings.HostLogLevel.Error => LogLevel.Error,
                NexusPipeline.Core.Settings.HostLogLevel.Fatal => LogLevel.Critical,
                _ => LogLevel.None
            };
            if (category?.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal) == true && minimum < LogLevel.Warning)
                minimum = LogLevel.Warning;
            return level >= minimum;
        });
        builder.WebHost.UseSockets(options => options.CreateBoundListenSocket = listener.CreateSocket);
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxConcurrentConnections = 64;
            options.Limits.MaxRequestBodySize = StrictJson.MaximumBytes;
            options.Limits.Http2.MaxStreamsPerConnection = 16;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
            if (mcpPort is { } endpoint) options.Listen(IPAddress.Loopback, endpoint);
            options.Listen(controlStartup.AllowRemoteAccess ? IPAddress.Any : IPAddress.Loopback, port);
        });
        await using var app = builder.Build();
        await using var desktop = nativeBinding is null ? null : new DesktopControl(nativeBinding, instance.InstanceId, contracts,
            lifecycle, new DesktopExitWatch(nativeBinding, lifecycle, app.Lifetime,
                ownedDesktop is null ? null : ownedDesktop.AwaitFamilyAsync), desktopSigner, desktopPresence, nativeClients,
            ownedDesktop is null ? null : settingsService.PublishDesktopMode, app.Lifetime.ApplicationStopping);
        await using var maintenance = new HostMaintenanceController(instance, runtime.Database, instanceLease, contracts,
            payloadRoots,
            lifecycle, resources, app.Lifetime, nativeBinding, maintenanceOrigin, ownedDesktop, services.Scheduling,
            desktop, serviceRestart, packages, port, mcpPort, controlStartup.AllowRemoteAccess);
        await using var automaticUpdates = new HostAutomaticUpdates(instance, runtime.Database, settingsService,
            updates, maintenance, packages, extensions, app.Lifetime.ApplicationStopping, null);
        var initialSource = Path.Combine(payloadRoots.HostPayloadRoot, "package-info", "initial-extensions");
        var initializer = new InitialExtensionInstaller(instance, runtime.Database, instanceLease, contracts, payloadRoots,
            resources, runtime.Recovery, extensions, null);
#if NEXUS_FAST_BUILD
        var initializeInitialExtensions = false;
#else
        var initializeInitialExtensions = !simulation;
#endif
        var showBeforeInitialExtensions = initializeInitialExtensions && showStartupProgress &&
            startup?.Intent is { Mode: UpdateWindowMode.Desktop, Visible: true } &&
            !controlStartup.AllowRemoteAccess && !controlStartup.McpEnabled && !savedStartup.Updates.AutoApplyEnabled &&
            !automaticUpdates.HasStartupPending && initializer.IsPending(initialSource);
        var initialStartup = new InitialExtensionStartup(showBeforeInitialExtensions);
        using var editShutdown = app.Lifetime.ApplicationStopping.Register(configurationEdits.PreventNewBegins);
        using var bearerVerifier = new ControlBearerVerifier(instance, runtime.Database, instanceLease, runtime.Recovery, secretService);
        var controlAuthority = new ControlAuthentication(instance.InstanceId, controlStartup.AllowRemoteAccess,
            mcpPort, settingsService.ReadControlSettings, bearerVerifier, TimeProvider.System, serviceRestart.Previous,
            app.Lifetime.ApplicationStopping);
        await using var controlTokens = new ControlTokenService(instance, runtime.Database, instanceLease, resources,
            secretService, nativeBinding, app.Lifetime.ApplicationStopping);
        app.Use((HttpContext context, RequestDelegate next) => ControlExceptionBoundary.InvokeAsync(context, next, instance.InstanceId));
        app.UseRouting();
        app.Use(new ControlRequestLimits().InvokeAsync);
        app.Use(controlAuthority.InvokeAsync);
        if (showBeforeInitialExtensions) app.Use(initialStartup.InvokeAsync);
        var availableCapabilities = new HashSet<NexusPipeline.Core.Control.ControlCapability>
            {
                NexusPipeline.Core.Control.ControlCapability.CompletionLocal,
                NexusPipeline.Core.Control.ControlCapability.MediaGrant,
                NexusPipeline.Core.Control.ControlCapability.ExtensionsWrite,
                NexusPipeline.Core.Control.ControlCapability.ExtensionsRead,
                NexusPipeline.Core.Control.ControlCapability.NativeConfigurationOpen,
                NexusPipeline.Core.Control.ControlCapability.AutomationExchange,
                NexusPipeline.Core.Control.ControlCapability.CapabilitiesRead,
                NexusPipeline.Core.Control.ControlCapability.OperationsRead,
                NexusPipeline.Core.Control.ControlCapability.StatusRead,
                NexusPipeline.Core.Control.ControlCapability.DoctorRead,
                NexusPipeline.Core.Control.ControlCapability.MaintenanceRead,
                NexusPipeline.Core.Control.ControlCapability.MaintenanceWrite,
                NexusPipeline.Core.Control.ControlCapability.MaintenanceRestart,
                NexusPipeline.Core.Control.ControlCapability.AutomationRead,
                NexusPipeline.Core.Control.ControlCapability.AutomationWrite,
                NexusPipeline.Core.Control.ControlCapability.AutomationDeclare,
                NexusPipeline.Core.Control.ControlCapability.AutomationDelete,
                NexusPipeline.Core.Control.ControlCapability.SchedulingRead,
                NexusPipeline.Core.Control.ControlCapability.ConfigurationRead,
                NexusPipeline.Core.Control.ControlCapability.ConfigurationEdit,
                NexusPipeline.Core.Control.ControlCapability.ConfigurationRepair,
                NexusPipeline.Core.Control.ControlCapability.ExecutionPreview,
                NexusPipeline.Core.Control.ControlCapability.ExecutionStart,
                NexusPipeline.Core.Control.ControlCapability.ExecutionCancel,
                NexusPipeline.Core.Control.ControlCapability.RecordsRead,
                NexusPipeline.Core.Control.ControlCapability.LogsRead,
                NexusPipeline.Core.Control.ControlCapability.ImagesRead,
                NexusPipeline.Core.Control.ControlCapability.RecordsRetire,
                NexusPipeline.Core.Control.ControlCapability.SettingsRead,
                NexusPipeline.Core.Control.ControlCapability.SettingsWrite,
                NexusPipeline.Core.Control.ControlCapability.SecretStatus,
                NexusPipeline.Core.Control.ControlCapability.SecretRead,
                NexusPipeline.Core.Control.ControlCapability.SecretWrite,
                NexusPipeline.Core.Control.ControlCapability.NotificationsRead,
                NexusPipeline.Core.Control.ControlCapability.NotificationsWrite,
                NexusPipeline.Core.Control.ControlCapability.NotificationsDelete,
                NexusPipeline.Core.Control.ControlCapability.NotificationsTest
            };
        if (desktop is not null) availableCapabilities.Add(NexusPipeline.Core.Control.ControlCapability.Desktop);
        new ControlQueries(controlAuthority, operations, instance.InstanceId, () => desktop?.VerificationKeyBase64, availableCapabilities).Map(app);
        new LocalTokenControl(controlAuthority, controlTokens, instance.InstanceId).Map(app);
        new HostSecretsControl(controlAuthority, secretService, instance.InstanceId).Map(app);
        var notificationCatalog = new NexusPipeline.Platform.Notifications.NotificationCatalogService(instance, runtime.Database,
            instanceLease, resources, runtime.Recovery, contracts, null);
        var notificationUseCases = new NexusPipeline.Host.Control.Notifications.NotificationUseCases(instance.InstanceId,
            notificationCatalog, services.Notifications, secretService);
        new NotificationControl(controlAuthority, notificationUseCases, contracts).Map(app);
        new DailyOutcomeControl(controlAuthority, new NexusPipeline.Platform.Records.DailyOutcomeReader(runtime.Database, TimeProvider.System),
            () => definitions.Read().Scripts.Select(script => script.Id),
            () => notificationCatalog.Read().Tasks.Select(task => task.Id)).Map(app);
        new ServiceSettingsControl(controlAuthority, settingsService, contracts).Map(app);
        new HostSettingsControl(controlAuthority, new NexusPipeline.Host.Control.Settings.SettingsUseCases(settingsService), contracts).Map(app);
        var interfacePreferences = new InterfacePreferences(instanceLease, resources, configuration);
        new InterfaceControl(controlAuthority, interfacePreferences, contracts).Map(app);
        var exchange = new NexusPipeline.Host.Control.Automation.ExchangeUseCases(definitions, automationImports, new AutomationBundleCodec(contracts));
        new AutomationExchangeControl(controlAuthority, exchange, contracts).Map(app);
        new ExtensionControl(controlAuthority, new NexusPipeline.Host.Control.Extensions.ExtensionUseCases(packages, extensions,
            extensionOperations, app.Lifetime.ApplicationStopping, () => initialStartup.Pending), contracts).Map(app);
        new LocalExtensionControl(controlAuthority, packages, () => initialStartup.Pending).Map(app);
        new ExtensionDetailsControl(controlAuthority, new ExtensionDetailsReader(instance, runtime.Database, instanceLease, contracts, payloadRoots)).Map(app);
        var extensionFrontend = new ExtensionFrontendControl(controlAuthority, extensions.Activator); extensionFrontend.Map(app);
        if (desktop is not null) new NativeFrontendControl(controlAuthority, extensionFrontend.Clients, desktop, nativeClients).Map(app);
        if (desktop is not null) new DesktopLoginControl(controlAuthority, desktop, browserLogins, contracts).Map(app);
        var nativeEditor = new NativeEditorService(instance, runtime.Database, contracts, instanceLease, resources, configurationEdits);
        var bindingEditor = new BindingEditorService(instance, runtime.Database, contracts, resources, configurationEdits, nativeEditor,
            new ScriptSourceService(instance, runtime.Database, instanceLease, resources, contracts, payloadRoots, extensions.Activator));
        new NativeConfigurationControl(controlAuthority, nativeEditor, bindingEditor, configurationEdits, contracts).Map(app);
        new ConfigurationImportControl(controlAuthority, configurationImports).Map(app);
        await using var mediaControl = new NexusPipeline.Host.Control.Media.MediaUseCases(instance.InstanceId, services.LiveMedia);
        new MediaControl(controlAuthority, mediaControl, contracts).Map(app);
        var doctor = new RuntimeDoctor(instance, runtime.Database, runtime.Recovery, null)
            { Configuration = configuration };
        var runtimeUseCases = new NexusPipeline.Host.Control.Runtime.RuntimeUseCases(doctor, services.Consumer, services.Notifications,
            automaticUpdates, services.Scheduling, services.Retention, new(payloadRoots.HostPayloadRoot, port, mcpPort, definitions.Read, extensions),
            storageAdmission);
        new RuntimeStorageControl(controlAuthority, configuration, runtime.Database, instance).Map(app);
        new DebugControl(controlAuthority, configuration, debugSession,
            new(debugStorage, debugSession, instanceLease, configuration, runtime.Database, lifecycle, resources,
                app.Lifetime, ownedDesktop, desktop, launchDesktop, port, settingsService), running).Map(app);
        var recordUseCases = new NexusPipeline.Host.Control.Records.RecordUseCases(
            new NexusPipeline.Platform.Records.RunRecordStore(runtime.Database),
            new NexusPipeline.Platform.Execution.AttemptHistoryReader(runtime.Database, instance),
            new LogCatalogReader(instance, runtime.Database),
            new ExecutionLogReader(instance, runtime.Database, contracts),
            new ImageCatalogReader(instance, runtime.Database),
            new NexusPipeline.Platform.Records.RunRetentionService(instance, runtime.Database,
                contracts, instanceLease, resources, runtime.Recovery));
        var eventFeed = new NexusPipeline.Host.Control.Events.ControlEventFeed(instance.InstanceId,
            () => new(runtime.Database.CommitSequence, runtime.Recovery.Current.Revision, ExecutionRevision(),
                interfacePreferences.ChangeVersion, ExtensionFrontendControl.Identity(extensions.Activator), initialStartup.Pending,
                configuration.Read(refresh: false).Revision), () =>
        {
            var statistics = doctor.ReadControlSnapshot();
            var recovery = runtime.Recovery.Current;
            return new { mutationSequence = runtime.Database.CommitSequence, executionRevision = ExecutionRevision(),
                catalogRevision = statistics.CatalogRevision, settingsRevision = statistics.SettingsRevision,
                notificationCatalogRevision = statistics.NotificationCatalogRevision,
                interfaceRevision = interfacePreferences.PublishedRevision,
                extensionGeneration = ExtensionFrontendControl.Identity(extensions.Activator),
                initialExtensions = initialStartup.Pending ? "installing" : null,
                admission = recovery.IsReady && recovery.Isolations.Count == 0 && recovery.ResourceHolds.Count == 0 ? "Ready" : "Blocked",
                recoveryRevision = recovery.Revision, pendingOperations = statistics.Counts.PendingOperations,
                attempts = statistics.Counts.Attempts, completedRuns = statistics.Counts.CompletedRuns };
        });
        runtime.Database.Committed += eventFeed.NotifyChanged;
        runtime.Recovery.Changed += eventFeed.NotifyChanged;
        execution.ProgressChanged += eventFeed.NotifyChanged;
        if (simulation) running.Changed += eventFeed.NotifyChanged;
        interfacePreferences.PublishedChanged += eventFeed.NotifyChanged;
        configuration.Changed += eventFeed.NotifyChanged;
        configuration.Changed += runtime.Database.NotifyAdmissionChanged;
        extensions.Activator.PublishedChanged += eventFeed.NotifyChanged;
        extensions.Activator.PublishedChanged += services.Scheduling.InvalidateProviderPlans;
        services.Scheduling.Configuration = configuration;
        initialStartup.Changed += eventFeed.NotifyChanged;
        using var eventStopping = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
        var eventProjection = eventFeed.RunAsync(eventStopping.Token);
        new ControlEvents(controlAuthority, eventFeed).Map(app);
        new ExecutionReadControl(controlAuthority, execution, new LiveLogReader(instance, instanceLease), simulation ? running : null).Map(app);
        WebAssets.Map(app);
        new RuntimeQueries(controlAuthority, runtimeUseCases).Map(app);
        new MaintenanceControl(controlAuthority, maintenance, serviceRestart).Map(app);
        new HostUpdateControl(controlAuthority, updates, contracts).Map(app);
        new ExecutionControl(controlAuthority, executionControlUseCases, contracts).Map(app);
        new AutomationControl(controlAuthority, automationControl, new AutomationControlCodec(contracts),
            new NexusPipeline.Host.Control.Automation.AccountSummaries(definitions,
                new NexusPipeline.Platform.Records.RecordSummaryReader(runtime.Database, null), execution, TimeProvider.System, simulation ? running : null),
            configurationEdits.Drafts).Map(app);
        new EmulatorControl(controlAuthority, emulators, contracts).Map(app);
        new ConfigurationValueControl(controlAuthority, configurationValues, contracts).Map(app);
        new ConfigurationReadControl(controlAuthority, new ConfigurationOverviewReader(instance, runtime.Database, instanceLease, contracts, providers)).Map(app);
        var adapterControl = new AdapterControl(controlAuthority, new NexusPipeline.Host.Control.Configuration.AdapterUseCases(taskAdapters), contracts);
        adapterControl.Map(app);
        adapterControl.MapDraftDiscovery(app, taskAdapters, configurationEdits.Drafts);
        var scriptProjects = new ScriptProjectService(instance, runtime.Database, instanceLease, resources, contracts, payloadRoots, extensions.Activator);
        var scriptSources = new NexusPipeline.Host.Control.Configuration.SourceUseCases(
            new ScriptSourceService(instance, runtime.Database, instanceLease, resources, contracts, payloadRoots, extensions.Activator), contracts);
        new ScriptSourceControl(controlAuthority, scriptSources).Map(app);
        var projectUseCases = new NexusPipeline.Host.Control.Configuration.ProjectUseCases(projectCompilation, projectPreviews, contracts, scriptProjects);
        new ProjectControl(controlAuthority, projectUseCases).Map(app);
        new ProjectFrontendControl(instance.InstanceId, controlAuthority, extensionFrontend, projectUseCases, contracts, configurationEdits.Drafts).Map(app);
        new RecordControl(controlAuthority, recordUseCases, contracts).Map(app);
        new RecordSummaryControl(controlAuthority, new NexusPipeline.Platform.Records.RecordSummaryReader(runtime.Database, instance),
            new NexusPipeline.Platform.Records.RecordDisplayReader(instance, runtime.Database, contracts)).Map(app);
        new ExecutionReportControl(controlAuthority, new ExecutionLogReader(instance, runtime.Database, contracts), simulation ? running : null).Map(app);
        new NexusPipeline.Host.Control.Mcp.McpControl(controlAuthority,
            new NexusPipeline.Host.Control.Mcp.McpControlTools(
                new NexusPipeline.Host.Control.Mcp.McpNotificationTools(notificationUseCases),
                new NexusPipeline.Host.Control.Mcp.McpRecordTools(recordUseCases, runtimeUseCases),
                new NexusPipeline.Host.Control.Mcp.McpExecutionTools(executionControlUseCases, contracts),
                new NexusPipeline.Host.Control.Mcp.McpAutomationTools(automationControl, emulators, contracts, scriptSources),
                new NexusPipeline.Host.Control.Mcp.McpConfigurationTools(configurationValues, configurationImports),
                new NexusPipeline.Host.Control.Mcp.McpProjectTools(projectUseCases),
                new NexusPipeline.Host.Control.Mcp.McpOperationTools(operations, availableCapabilities))).Map(app);
        desktop?.Map(app);
        secrets.Map(app);
        new CompletionLocalControl(services.Completion, controlAuthority).Map(app);
        try
        {
            if (showBeforeInitialExtensions)
            {
                await StartControlAsync();
                await progress!.PresentInterfaceAsync();
            }
            if (!showBeforeInitialExtensions) progress?.Advance(StartupStage.InstallingExtensions);
            if (installationBundle is { } bundle)
            {
                await packages.InstallLocalAsync(bundle.Directory, bundle.Channel, false);
                return 0;
            }
            if (initializeInitialExtensions)
                using (StartupProfile.Begin("extensions.initial", null))
                    await initializer.InitializeAsync(initialSource, app.Lifetime.ApplicationStopping);
            if (!showBeforeInitialExtensions) progress?.Advance(StartupStage.StartingExtensions);
            using (StartupProfile.Begin("extensions.start", null))
                await extensions.StartAsync(CancellationToken.None);
            if (!showBeforeInitialExtensions) await StartControlAsync();

            services.Start(app.Lifetime);
            if (!simulation) packages.StartCleanup(null);
            initialStartup.Complete();
            if (!simulation)
                _ = packages.ScanLocalIntakeAsync().ContinueWith(fault =>
                    app.Logger.LogWarning(fault.Exception, "Local extension scan failed"),
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            if (progress is not null) await progress.CompleteAsync();
            serviceRestart.Ready();
            if (serviceRestart.Previous is not null && startup is not null)
                await startup.RefreshAsync(port, savedStartup.Desktop);
            var webAddress = app.Urls.Single(value => new Uri(value).Port != mcpPort);
            var advertised = new UriBuilder(webAddress) { Host = IPAddress.Loopback.ToString() }.Uri.GetLeftPart(UriPartial.Authority);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                kind = "host.ready", instanceId = instance.InstanceId,
                address = advertised, processId = Environment.ProcessId,
                desktopVerificationKey = desktop?.VerificationKeyBase64
            }));
            using var windowStop = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
            var updateWindow = !simulation && UpdateWindowHost.IsDefault(payloadRoots.HostPayloadRoot, instance)
                ? UpdateWindowHost.ServeAsync(payloadRoots.HostPayloadRoot, updates, maintenance, settingsService,
                    windowIntent ?? new(UpdateWindowMode.Headless, false, "/"), windowStop.Token, default)
                : Task.CompletedTask;
            if (!simulation) automaticUpdates.Start(serviceRestart.Previous is null && !startupConfig.SettingsInvalid);
            try { await app.WaitForShutdownAsync(); }
            finally { windowStop.Cancel(); await updateWindow; }
        }
        catch (OperationCanceledException) when (app.Lifetime.ApplicationStopping.IsCancellationRequested) { }
        finally
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                try { await app.StopAsync(deadline.Token); }
                finally
                {
                    await eventStopping.CancelAsync();
                    try { await eventProjection; }
                    finally { await packages.StopAsync(TimeSpan.FromSeconds(10)); }
                }
            }
            finally
            {
                try
                {
                    await StopExecutionAsync();
                }
                finally
                {
                    try { await providers.StopMonitorAsync(); }
                    finally { await extensions.StopAsync(TimeSpan.FromSeconds(10)); }
                }
            }
        }
        return 0;

        long ExecutionRevision() => simulation ? running.Revision : execution.ProgressRevision;

        async Task StopExecutionAsync()
        {
            try { await mediaControl.DisposeAsync(); }
            finally
            {
                try { await configurationEdits.StopAsync(TimeSpan.FromSeconds(10)); }
                finally { await services.StopAsync(); }
            }
        }

        async Task StartControlAsync()
        {
            progress?.Advance(StartupStage.StartingServer);
            await app.StartAsync();
            progress?.Advance(StartupStage.StartingDesktop);
            if (progress is not null) await progress.ConfigureAsync(port, savedStartup.Desktop);
        }
    }
}
