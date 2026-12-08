using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Collections.Immutable;

namespace NexusPipeline.Platform.Processes;

[SupportedOSPlatform("windows")]
internal sealed class JobTargetLifetime(SafeKernelHandle job)
{
    private readonly object _gate = new();
    private bool _stopRequested, _disposed, _retained;

    internal T UseOwned<T>(Func<T> action)
    {
        lock (_gate)
        {
            RequireOwned();
            if (_stopRequested) throw new IOException("execution_target_stop_already_requested");
            return action();
        }
    }

    internal Task<bool> BeginStop(Func<Task<bool>> action)
    {
        lock (_gate) { RequireOwned(); _stopRequested = true; return action(); }
    }

    internal bool BeginDispose(Action markOwnerDisposed)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            markOwnerDisposed(); _disposed = true; return true;
        }
    }

    internal void Retain()
    {
        lock (_gate)
        {
            RequireOwned();
            if (_stopRequested) throw new IOException("execution_target_stop_already_requested");
            var limits = ReadLimits();
            limits.Basic.Flags &= ~0x00002000U;
            if (!JobNative.SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<JobNative.ExtendedLimits>()))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            _retained = true;
        }
    }

    private void RequireOwned()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_retained) throw new IOException("execution_target_lifetime_ownership_transferred");
    }

    internal uint ReadFlags() => ReadLimits().Basic.Flags;

    private JobNative.ExtendedLimits ReadLimits() => JobStateReader.Limits(job);
}

internal sealed record OwnedTargetInventory(ImmutableArray<ProcessIdentity> AllFamily, ImmutableArray<ProcessIdentity> LivingFamily, uint TotalProcesses,
    uint ActiveProcesses, int RetainedKernelObjects, uint LimitFlags);
