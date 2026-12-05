using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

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
