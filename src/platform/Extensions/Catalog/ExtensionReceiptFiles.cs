using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

internal static class ExtensionReceiptFiles
{
    private static RuntimeFilePayloads Packages(RuntimeInstance instance) =>
        new(Path.Combine(instance.RuntimeRoot, "extensions", ".receipts"), ".zip");

    internal static string PackagePath(RuntimeInstance instance, BlobReference reference) => Packages(instance).PathFor(reference);

    internal static FileStream? OpenPackage(RuntimeInstance instance, BlobReference reference) => Packages(instance).TryOpen(reference, true);

    internal static void SavePackage(RuntimeInstance instance, Stream source, BlobReference reference, CancellationToken cancellation) =>
        Packages(instance).Save(source, reference.SizeBytes, reference, cancellation);
}
