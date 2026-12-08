using System.Runtime.Versioning;
using System.Collections.Immutable;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
internal sealed class ProviderLauncher : IDisposable
{
    private readonly ExecutionProviderRegistry.PreparedExecutionProvider _provider;
    private readonly ExecutionValuesInterpreterImage _image;
    private readonly ExecutionPlanStep _step;
    private readonly Guid _instanceId, _attemptId;
    private OwnedWorkerJob? _job;
    private IDisposable? _package;
    private RetainedResourceReferences? _references;
    private OwnedWorkerIdentity? _root;
    private bool _finished;
    internal bool StartFailed { get; private set; }

    internal ProviderLauncher(ResourceLeaseManager resources, AcceptedExecutionAdmission accepted, ExecutionPlanStep step)
    {
        var total = accepted.Prepared.Total.Plan.ReadWire();
        _instanceId = Guid.Parse(total.InstanceId);
        _attemptId = Guid.Parse(accepted.Prepared.Attempt.Plan.ReadWire().AttemptId);
        _step = step;
        _image = step.Provider!.Launcher!.Image;
        _provider = accepted.Prepared.Providers[step.StepId];
        var claims = ProviderLauncherReferences.ReadLive(step, _provider);
        ProviderLauncherReferences.RequireSubset(total, claims, _provider.ExtensionId);
        try
        {
            _package = _provider.Use(package => package.Hold());
            _references = accepted.Root.RetainReferences(resources, accepted.Identity.OperationId, claims);
            _provider.ClaimRetainedReservation();
        }
        catch { _references?.Dispose(); _package?.Dispose(); throw; }
    }

    internal void Start()
    {
        var job = _job = new OwnedWorkerJob();
        job.ObserveProcessIdentities(_ => { }, null);
        try
        {
            _root = _provider.Use(_ => job.StartFrozen(_image.Path, _step.Provider!.Launcher!.Arguments,
                _step.WorkingDirectory, _instanceId, _attemptId, _ => { }, null, CommandLineSyntax.ArgumentVector, null, false));
        }
        catch (System.ComponentModel.Win32Exception) { StartFailed = true; throw; }
    }

    internal async Task FinishAsync(TimeSpan timeout, bool retain)
    {
        if (_finished) return;
        if (_job is { } job)
        {
            if (retain && _root is { } root && CanRetain(job, root))
            {
                job.RetainTarget();
                _provider.KeepRetained(new ProviderLauncherLifetime(_provider.RetainedReservationId, job, _package!, _references!));
                _job = null; _package = null; _references = null;
            }
            else if (!await job.StopAsync(timeout).ConfigureAwait(false))
                throw new IOException("execution_provider_launcher_stop_unconfirmed");
        }
        _finished = true;
    }

    private bool CanRetain(OwnedWorkerJob job, OwnedWorkerIdentity root)
    {
        var inventory = job.CaptureTargetInventory();
        return inventory.ActiveProcesses > 0 && inventory.LivingFamily.Length == inventory.ActiveProcesses &&
            inventory.LivingFamily.All(member => member.UserSid == root.UserSid && member.IsElevated == root.IsElevated &&
                StringComparer.OrdinalIgnoreCase.Equals(member.ImagePath, _image.Path));
    }

    public void Dispose()
    {
        if (_references is not null) _provider.ReleaseRetainedReservation(_provider.RetainedReservationId);
        _job?.Dispose(); _package?.Dispose(); _references?.Dispose();
        _job = null; _package = null; _references = null;
    }
}

[SupportedOSPlatform("windows")]
internal sealed class ProviderLauncherLifetime(Guid id, OwnedWorkerJob job, IDisposable package, RetainedResourceReferences references)
{
    internal Guid Id { get; } = id;

    internal async Task WaitForEndAsync(CancellationToken stopping)
    {
        try { await job.AwaitEmptyFamilyAsync(stopping).ConfigureAwait(false); }
        finally
        {
            using (references)
            using (package)
                job.Dispose();
        }
    }
}

internal static class ProviderLauncherReferences
{
    [SupportedOSPlatform("windows")]
    internal static ImmutableArray<ResourceClaim> ReadLive(ExecutionPlanStep step,
        ExecutionProviderRegistry.PreparedExecutionProvider prepared) => prepared.Use(package =>
    {
        if (step.Provider?.Launcher is null || package.Declaration.Launcher is null ||
            step.Provider.ExtensionId != prepared.ExtensionId || step.Provider.ActivationId != prepared.ActivationId.ToString("D"))
            throw new IOException("execution_provider_launcher_authority_unbound");
        var claims = PhysicalResourceAdmission.Read(package.Root, ResourceClaimMode.Reference, includeDescendants: true)
            .Concat(PhysicalResourceAdmission.Read(package.ArchivePath, ResourceClaimMode.Reference, includeDescendants: false))
            .Append(new ResourceClaim("extension:" + prepared.ExtensionId, ResourceClaimMode.Reference));
        return PhysicalResourceAdmission.Merge(claims);
    });

    internal static void RequireSubset(ExecutionPlan total, IReadOnlyList<ResourceClaim> references, string extensionId)
    {
        var frozen = ExecutionPlanResources.Claims(total);
        if (references.Count is < 1 or > 4096 ||
            references.Any(claim => claim is null || claim.Mode != ResourceClaimMode.Reference ||
                !frozen.Contains(claim)) ||
            references.Select(claim => claim.ResourceKey).Distinct(StringComparer.Ordinal).Count() != references.Count ||
            !references.Contains(new ResourceClaim("extension:" + extensionId, ResourceClaimMode.Reference)))
            throw new IOException("execution_provider_launcher_reference_unavailable");
    }

    internal static void RequireCanRetain(ExecutionPlanStep step, IReadOnlyDictionary<string, ResourceClaimMode> physical)
    {
        if (step.Provider?.Launcher is null) return;
        foreach (var claim in PhysicalResourceAdmission.Read(step.Provider.PackageRoot, ResourceClaimMode.Reference, includeDescendants: true)
            .Concat(PhysicalResourceAdmission.Read(step.Provider.PackageArchive.Path, ResourceClaimMode.Reference, includeDescendants: false)))
            if (!physical.TryGetValue(claim.ResourceKey, out var mode) || mode != ResourceClaimMode.Reference)
                throw new IOException("execution_provider_launcher_reference_unavailable");
    }
}
