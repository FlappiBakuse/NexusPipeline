using System.ComponentModel;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Processes;

public sealed record ProcessIdentity(int ProcessId, DateTime CreatedAtUtc, string ImagePath, string ImageSha256, string UserSid, bool IsElevated);
internal readonly record struct KernelProcessIdentity(int ProcessId, DateTime CreatedAtUtc, string ImagePath)
{
    internal static KernelProcessIdentity From(ProcessIdentity value) => new(value.ProcessId, value.CreatedAtUtc, value.ImagePath);
}

internal readonly record struct ProcessIdentityMetadata(int ProcessId, DateTime CreatedAtUtc, string ImagePath, string UserSid, bool IsElevated)
{
    internal static ProcessIdentityMetadata From(ProcessIdentity value) =>
        new(value.ProcessId, value.CreatedAtUtc, value.ImagePath, value.UserSid, value.IsElevated);
}

[SupportedOSPlatform("windows")]
public static class ProcessIdentityReader
{
    public static ProcessIdentity Read(int processId)
    {
        if (processId <= 0) throw new ArgumentOutOfRangeException(nameof(processId));
        if (processId == Environment.ProcessId && ProcessIdentityScope.ReadCurrent() is { } current) return current;
        using var process = JobNative.OpenProcess(0x1000, false, processId);
        if (process.IsInvalid) throw Failure();
        return Read(process, processId);
    }

    internal static ProcessIdentity Read(SafeKernelHandle process, int processId)
    {
        var metadata = ReadMetadata(process, processId);
        if (processId == Environment.ProcessId && ProcessIdentityScope.ReadCurrent() is { } current &&
            ProcessIdentityMetadata.From(current) == metadata) return current;
        using var file = File.OpenRead(metadata.ImagePath);
        using var timing = Storage.StartupProfile.Measure("process.image-hash");
        return new(metadata.ProcessId, metadata.CreatedAtUtc, metadata.ImagePath,
            // lint-allow: PERF_SHA256_HOT_PATH_GUARD - Preserve the protected process digest used by desktop authorization and maintenance identity proofs.
            Convert.ToHexStringLower(SHA256.HashData(file)), metadata.UserSid, metadata.IsElevated);
    }

    internal static KernelProcessIdentity ReadKernel(SafeKernelHandle process, int processId)
    {
        if (!JobNative.GetProcessTimes(process, out var created, out _, out _, out _)) throw Failure();
        var image = new StringBuilder(512);
        uint length = (uint)image.Capacity;
        if (!JobNative.QueryFullProcessImageNameW(process, 0, image, ref length))
        {
            if (Marshal.GetLastPInvokeError() != 122) throw Failure();
            image.EnsureCapacity(32768);
            length = (uint)image.Capacity;
            if (!JobNative.QueryFullProcessImageNameW(process, 0, image, ref length)) throw Failure();
        }
        return new(processId, DateTime.FromFileTimeUtc(created), image.ToString());
    }

    internal static ProcessIdentity ReadOwned(SafeKernelHandle process, int processId)
    {
        var kernel = ReadKernel(process, processId);
        return new(kernel.ProcessId, kernel.CreatedAtUtc, kernel.ImagePath, string.Empty, string.Empty, false);
    }

    internal static ProcessIdentityMetadata ReadMetadata(int processId)
    {
        using var process = JobNative.OpenProcess(0x1000, false, processId);
        if (process.IsInvalid) throw Failure();
        return ReadMetadata(process, processId);
    }

    internal static ProcessIdentityMetadata ReadMetadata(SafeKernelHandle process, int processId)
    {
        var kernel = ReadKernel(process, processId);
        if (!JobNative.OpenProcessToken(process, 8, out var token)) throw Failure();
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
        {
            if (!JobNative.GetTokenInformation(token, 20, out var elevated, sizeof(int), out _)) throw Failure();
            return new(kernel.ProcessId, kernel.CreatedAtUtc, kernel.ImagePath,
                identity.User?.Value ?? throw new IOException("Process user identity unavailable"), elevated != 0);
        }
    }

    private static Win32Exception Failure() => new(Marshal.GetLastPInvokeError());
}

[SupportedOSPlatform("windows")]
internal sealed class ProcessIdentityLease : IDisposable
{
    private readonly object _gate = new();
    private readonly StableDirectoryLease _directory;
    private readonly FileStream _image;
    private readonly string _path;
    private readonly string _sha256;
    private bool _disposed;

    private ProcessIdentityLease(string path, StableDirectoryLease directory, FileStream image, PcTargetImage? expected)
    {
        _path = path; _directory = directory; _image = image;
        var identity = PhysicalObjectIdentity.Read(image.SafeFileHandle);
        if (PhysicalObjectIdentity.Read(path) != identity) throw new IOException("process_image_identity_changed");
        if (expected is not null && (!StringComparer.OrdinalIgnoreCase.Equals(path, expected.Path) ||
            image.Length != expected.SizeBytes || identity != expected.Identity)) throw new IOException("process_image_identity_changed");
        using var timing = StartupProfile.Measure("process.image-hash");
        // lint-allow: PERF_SHA256_HOT_PATH_GUARD - Preserve the executable digest used by protected image bindings and persisted maintenance evidence.
        _sha256 = Convert.ToHexStringLower(SHA256.HashData(image));
        if (expected is not null && _sha256 != expected.Sha256) throw new IOException("process_image_identity_changed");
    }

    internal static ProcessIdentityLease HoldCurrent()
    {
        using var process = JobNative.OpenProcess(0x1000, false, Environment.ProcessId);
        var metadata = ProcessIdentityReader.ReadMetadata(process, Environment.ProcessId);
        return HoldImage(metadata.ImagePath);
    }

    internal static ProcessIdentityLease HoldImage(string path) => HoldImage(path, null);

    internal static ProcessIdentityLease HoldImage(PcTargetImage expected) => HoldImage(expected.Path, expected);

    private static ProcessIdentityLease HoldImage(string path, PcTargetImage? expected)
    {
        path = PhysicalPathPolicy.NormalizeWithoutLinks(path);
        var directory = StableDirectoryLease.Acquire(Path.GetDirectoryName(path)!);
        try
        {
            var image = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try { return new(path, directory, image, expected); }
            catch { image.Dispose(); throw; }
        }
        catch { directory.Dispose(); throw; }
    }

    internal string Sha256
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _sha256;
            }
        }
    }

    internal bool HasConsoleSubsystem()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _image.Position = 0;
            using var reader = new PEReader(_image, PEStreamOptions.LeaveOpen);
            return reader.PEHeaders.PEHeader?.Subsystem == Subsystem.WindowsCui;
        }
    }

    internal ProcessIdentity ReadCurrent()
    {
        using var timing = StartupProfile.Measure("writer.identity");
        using var process = JobNative.OpenProcess(0x1000, false, Environment.ProcessId);
        return Read(process, Environment.ProcessId);
    }

    internal ProcessIdentity Read(SafeKernelHandle process, int processId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var metadata = ProcessIdentityReader.ReadMetadata(process, processId);
            if (!StringComparer.OrdinalIgnoreCase.Equals(metadata.ImagePath, _path)) throw new IOException("process_image_identity_changed");
            return new(metadata.ProcessId, metadata.CreatedAtUtc, metadata.ImagePath, _sha256, metadata.UserSid, metadata.IsElevated);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _image.Dispose(); } finally { _directory.Dispose(); }
        }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class ProcessIdentityScope : IDisposable
{
    [ThreadStatic] private static ProcessIdentityScope? _current;
    private readonly ProcessIdentityScope? _previous = _current;
    private readonly ProcessIdentityLease _identity;
    private readonly int _thread = Environment.CurrentManagedThreadId;
    private bool _disposed;

    internal ProcessIdentityScope(ProcessIdentityLease identity)
    { _identity = identity; _current = this; }

    internal static ProcessIdentity? ReadCurrent() => _current?._identity.ReadCurrent();

    public void Dispose()
    {
        if (_disposed) return;
        if (_thread != Environment.CurrentManagedThreadId || !ReferenceEquals(_current, this))
            throw new InvalidOperationException("process_identity_scope_order");
        _disposed = true; _current = _previous;
    }
}

[SupportedOSPlatform("windows")]
public static class WriterStopEvidence
{
    public static WriterState ObserveProcess(ProcessIdentity identity)
    {
        using var process = JobNative.OpenProcess(0x00101000, false, identity.ProcessId);
        if (process.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            return error == 87 || error == 5 && ProcessCreationProbe.WasReused(identity.ProcessId, identity.CreatedAtUtc.ToFileTimeUtc())
                ? WriterState.Stopped : WriterState.Unknown;
        }
        if (!JobNative.GetProcessTimes(process, out var created, out _, out _, out _)) return WriterState.Unknown;
        if (created != identity.CreatedAtUtc.ToFileTimeUtc()) return WriterState.Stopped;
        return JobNative.WaitForSingleObject(process, 0) switch
        {
            0 => WriterState.Stopped,
            258 => WriterState.Running,
            _ => WriterState.Unknown
        };
    }

    public static WriterState ObserveJob(string name, int sessionId)
    {
        using var current = System.Diagnostics.Process.GetCurrentProcess();
        if (sessionId != current.SessionId) return WriterState.Unknown;
        if (!name.StartsWith("Local\\NexusWorker-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[18..], "N", out _)) return WriterState.Unknown;
        using var job = JobNative.OpenJobObjectW(4, false, name);
        if (job.IsInvalid) return WriterState.Unknown;
        return JobStateReader.TryQuery<JobNative.Accounting>(job, 1)?.ActiveProcesses switch
        {
            null => WriterState.Unknown,
            0 => WriterState.Stopped,
            _ => WriterState.Running
        };
    }
}

[SupportedOSPlatform("windows")]
internal static class ProcessCreationProbe
{
    internal static bool WasReused(int processId, long originalCreation)
    {
        if (IntPtr.Size != 8 || processId <= 0 || originalCreation <= 0) return false;
        using var self = JobNative.OpenProcess(0x1000, false, Environment.ProcessId);
        if (self.IsInvalid || !JobNative.GetProcessTimes(self, out var selfCreation, out _, out _, out _)) return false;
        if (!NativeLibrary.TryLoad("ntdll.dll", typeof(ProcessCreationProbe).Assembly, DllImportSearchPath.System32, out var library)) return false;
        try
        {
            if (!NativeLibrary.TryGetExport(library, "NtQuerySystemInformation", out var address)) return false;
            var query = Marshal.GetDelegateForFunctionPointer<Query>(address);
            for (var size = 256 * 1024; size <= 16 * 1024 * 1024;)
            {
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    var status = query(5, buffer, size, out var returned);
                    if (status != unchecked((int)0xc0000004))
                        return status == 0 && returned is >= 88 && returned <= size &&
                            Read(buffer, returned, processId, originalCreation, selfCreation);
                    if (returned > 16 * 1024 * 1024) return false;
                    size = Math.Max(size * 2, returned);
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            return false;
        }
        finally { NativeLibrary.Free(library); }
    }

    private static bool Read(IntPtr buffer, int length, int processId, long originalCreation, long selfCreation)
    {
        long? observed = null;
        var selfMatches = false;
        for (int offset = 0, count = 0; offset <= length - 88 && count < 65536; count++)
        {
            var row = Marshal.PtrToStructure<ProcessHead>(buffer + offset);
            if (row.Id == Environment.ProcessId)
            {
                if (selfMatches || row.Created != selfCreation) return false;
                selfMatches = true;
            }
            if (row.Id == processId)
            {
                if (observed is not null || row.Created <= 0) return false;
                observed = row.Created;
            }
            if (row.Next == 0) return selfMatches && observed is > 0 && observed != originalCreation;
            if (row.Next < 88 || row.Next > length - offset - 88) return false;
            offset += checked((int)row.Next);
        }
        return false;
    }

    // Validate this Windows x64 prefix against our own handle before using another process's creation time.
    [StructLayout(LayoutKind.Explicit, Size = 88)]
    private struct ProcessHead
    {
        [FieldOffset(0)] internal uint Next;
        [FieldOffset(32)] internal long Created;
        [FieldOffset(80)] internal nint Id;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int Query(int information, IntPtr buffer, int length, out int returned);
}
