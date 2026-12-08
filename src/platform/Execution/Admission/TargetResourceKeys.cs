using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Storage;
using System.Security.Cryptography;
using System.Text;

namespace NexusPipeline.Platform.Execution;

internal static class TargetResourceKeys
{
    internal const string AndroidControl = "target:android:control";

    internal static ResourceClaim Pc(string path)
    {
        var identity = PhysicalPathPolicy.NormalizeSyntax(path).ToUpperInvariant();
        return new("target:pc:path:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.Unicode.GetBytes(identity))), ResourceClaimMode.Mutation);
    }

    internal static IReadOnlyList<ResourceClaim> Android(string endpoint, ResourceClaimMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        var normalized = ExecutionAndroidCommands.Endpoint(endpoint);
        return [new(AndroidControl, mode), new("target:android:endpoint:" + normalized, mode)];
    }
}
