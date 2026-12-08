using System.Runtime.Versioning;
using NexusPipeline.Extensibility.Emulation;
using NexusPipeline.Extensibility.Media;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Extensibility.Scheduling;
using NexusPipeline.Platform.Scheduling;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
internal sealed class InstalledEmulatorPort(InstalledActivation source, InstalledExtensionConsumption consumption,
    ExtensionScope scope, EmulatorProviderRegistry registry, ExtensionManifest manifest) : IEmulatorRegistration
{
    public async ValueTask RegisterAsync(string providerId, IEmulatorProvider provider, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider); cancellationToken.ThrowIfCancellationRequested(); source.RequireBeforeCallback();
        ProjectCompilerRegistry.RequireId(providerId);
        if (!manifest.Capabilities.Contains("emulator.provide", StringComparer.Ordinal) ||
            manifest.Managed?.Emulators?.Contains(providerId, StringComparer.Ordinal) != true)
            throw new UnauthorizedAccessException("emulator_provider_not_declared");
        var registration = registry.Register(scope, providerId, new Provider(consumption, provider));
        await scope.OwnAsync(registration).ConfigureAwait(false); source.RequireBeforeCallback();
    }

    private sealed class Provider(InstalledExtensionConsumption consumption, IEmulatorProvider inner) : IEmulatorProvider
    {
        public IReadOnlyList<EmulatorLayout> Layouts { get { using var use = consumption.Begin(); var result = inner.Layouts.ToArray(); use.RequireCurrent(); return result; } }
        public EmulatorTargetDescription Describe(EmulatorTarget target) { using var use = consumption.Begin(); var result = inner.Describe(target); use.RequireCurrent(); return result; }
        public async ValueTask<EmulatorDiscoveryResult> DiscoverAsync(IEmulatorInventory inventory, bool supportsAndroid, CancellationToken cancellationToken)
        {
            using var use = await consumption.BeginAsync(cancellationToken).ConfigureAwait(false);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, consumption.CallbackLifetime);
            var result = await inner.DiscoverAsync(inventory, supportsAndroid, lifetime.Token).ConfigureAwait(false);
            use.RequireCurrent(); cancellationToken.ThrowIfCancellationRequested(); return result;
        }
        public EmulatorTarget Select(IReadOnlyList<EmulatorSource> sources, string targetId, string? endpoint, bool supportsAndroid)
        {
            using var use = consumption.Begin();
            var result = inner.Select(sources, targetId, endpoint, supportsAndroid); use.RequireCurrent(); return result;
        }
        public IEmulatorSession Open(IEmulatorHost host, EmulatorTarget target)
        {
            using var use = consumption.Begin(); var result = inner.Open(host, target); use.RequireCurrent();
            return new Session(consumption, result);
        }
    }

    private sealed class Session(InstalledExtensionConsumption consumption, IEmulatorSession inner) : IEmulatorSession
    {
        public ValueTask<EmulatorAdbSession> StartAsync(CancellationToken cancellationToken) => CallAsync(inner.StartAsync, cancellationToken);
        public ValueTask<EmulatorCapture> CaptureAsync(CancellationToken cancellationToken) => CallAsync(inner.CaptureAsync, cancellationToken);
        public async ValueTask CloseAsync(bool explicitSelection, CancellationToken cancellationToken) =>
            _ = await CallAsync(async token => { await inner.CloseAsync(explicitSelection, token).ConfigureAwait(false); return true; }, cancellationToken).ConfigureAwait(false);
        public async ValueTask CancelAsync(CancellationToken cancellationToken) =>
            _ = await CallAsync(async token => { await inner.CancelAsync(token).ConfigureAwait(false); return true; }, cancellationToken).ConfigureAwait(false);
        private async ValueTask<T> CallAsync<T>(Func<CancellationToken, ValueTask<T>> callback, CancellationToken cancellation)
        {
            using var use = await consumption.BeginAsync(cancellation).ConfigureAwait(false);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation, consumption.CallbackLifetime);
            var result = await callback(lifetime.Token).ConfigureAwait(false); use.RequireCurrent(); cancellation.ThrowIfCancellationRequested(); return result;
        }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class InstalledSchedulePort(InstalledActivation source, InstalledExtensionConsumption consumption,
    IScheduleRegistrationPort inner, PersistentScheduleService scheduling, ExtensionScope scope) : IScheduleRegistrationPort
{
    public async ValueTask RegisterAsync(string providerId, IScheduledWorkHandler handler, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handler); cancellationToken.ThrowIfCancellationRequested();
        source.RequireBeforeCallback();
        IScheduledWorkHandler guarded = handler is IManualWorkHandler manual ? InstalledManualWork.Create(manual, consumption, scheduling, scope) :
            handler is IScheduledWorkPlanningHandler planning ? new Planning(consumption, planning, scheduling, scope) : new Execution(consumption, handler);
        await inner.RegisterAsync(providerId, guarded, cancellationToken).ConfigureAwait(false);
        source.RequireBeforeCallback();
    }

    private sealed class Execution(InstalledExtensionConsumption consumption, IScheduledWorkHandler handler) : IScheduledWorkHandler
    {
        public async ValueTask<ScheduledWorkResult> ExecuteAsync(ScheduledInvocation invocation, CancellationToken cancellationToken)
        {
            using var use = consumption.Begin();
            var result = await handler.ExecuteAsync(invocation, cancellationToken).ConfigureAwait(false);
            use.RequireCurrent(); return result;
        }
    }

    internal sealed class Planning(InstalledExtensionConsumption consumption, IScheduledWorkPlanningHandler handler,
        PersistentScheduleService scheduling, ExtensionScope scope)
        : IScheduledWorkPlanningHandler
    {
        public async ValueTask<ScheduledWorkPlans> ReadPlansAsync(CancellationToken cancellationToken)
        {
            using var use = consumption.Begin();
            var result = await handler.ReadPlansAsync(cancellationToken).ConfigureAwait(false);
            use.RequireCurrent(); return result;
        }

        public async ValueTask<ScheduledWorkResult> ExecuteAsync(ScheduledInvocation invocation, CancellationToken cancellationToken)
        {
            using var use = consumption.Begin();
            var result = await handler.ExecuteAsync(invocation, cancellationToken).ConfigureAwait(false);
            use.RequireCurrent(); return result;
        }

        public async ValueTask<ScheduledWorkResult> ExecutePlannedAsync(ScheduledPlannedInvocation invocation, CancellationToken cancellationToken)
        {
            var accepted = scheduling.PrepareInstalledCallback(scope, invocation);
            var root = accepted.AcquireRoot();
            try
            {
                return await consumption.InvokeAcceptedAsync(root, accepted.RequireCurrent,
                    () => handler.ExecutePlannedAsync(accepted.Invocation, cancellationToken), work: accepted,
                    invocationCancellation: cancellationToken, subjectId: null, clientId: default, frontendOperationId: default, isDesktopCall: false, acceptedUse: null).ConfigureAwait(false);
            }
            finally { root.Dispose(); await root.WhenReleased.ConfigureAwait(false); }
        }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class InstalledMediaPort(InstalledActivation source, InstalledExtensionConsumption consumption,
    IMediaPreviewRegistrationPort inner) : IMediaPreviewRegistrationPort
{
    public async ValueTask RegisterAsync(string providerId, IMediaFrameProvider provider, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider); cancellationToken.ThrowIfCancellationRequested();
        source.RequireBeforeCallback();
        await inner.RegisterAsync(providerId, new Provider(consumption, provider), cancellationToken).ConfigureAwait(false);
        source.RequireBeforeCallback();
    }

    private sealed class Provider(InstalledExtensionConsumption consumption, IMediaFrameProvider provider) : IMediaFrameProvider
    {
        public ValueTask<MediaFrameContent> CaptureAsync(MediaCapture request, CancellationToken cancellationToken) =>
            MediaContentStream.CaptureAsync(consumption, provider.CaptureAsync, request, cancellationToken);
    }
}

[SupportedOSPlatform("windows")]
internal sealed class InstalledScreenshotPort(InstalledExtensionConsumption consumption, IRunScreenshotPort inner)
    : IRunScreenshotPort
{
    public ValueTask<MediaFrameContent> CaptureAsync(MediaCapture request, CancellationToken cancellationToken) =>
        MediaContentStream.CaptureAsync(consumption, inner.CaptureAsync, request, cancellationToken);
}
