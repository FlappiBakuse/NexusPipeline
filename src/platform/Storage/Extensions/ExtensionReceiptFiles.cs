namespace NexusPipeline.Platform.Storage.Extensions;

internal static class ExtensionReceiptFiles
{
    private static string DirectoryFor(RuntimeInstance instance) => Path.Combine(instance.RuntimeRoot, "extensions", ".receipts");

    private static RuntimeFilePayloads Packages(RuntimeInstance instance) => new(DirectoryFor(instance), ".zip");
    private static RuntimeFilePayloads Proofs(RuntimeInstance instance) => new(DirectoryFor(instance), ".json");

    internal static string PackagePath(RuntimeInstance instance, BlobReference reference) => Packages(instance).PathFor(reference);

    internal static FileStream? OpenPackage(RuntimeInstance instance, BlobReference reference) => Packages(instance).TryOpen(reference);

    internal static void SavePackage(RuntimeInstance instance, string source, BlobReference reference, CancellationToken cancellation)
    {
        using var input = RuntimeFilePayloads.OpenSource(source);
        Packages(instance).Save(input, reference.SizeBytes, reference, cancellation);
    }

    internal static byte[] ReadProof(RuntimeInstance instance, BlobReference reference)
    {
        var file = ProofReference(reference);
        using var input = Proofs(instance).TryOpen(file) ?? throw new FileNotFoundException("extension_registry_proof_missing");
        var bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        return bytes;
    }

    internal static void SaveProof(RuntimePayloadStore payloads, BlobReference reference)
    {
        var file = ProofReference(reference);
        using var input = payloads.OpenVerified(reference);
        Proofs(payloads.Instance).Save(input, file.SizeBytes, file, CancellationToken.None);
    }

    private static BlobReference ProofReference(BlobReference reference)
    {
        if (!StoredPlanFormat.IsReference(reference)) throw new IOException("extension_registry_proof_invalid");
        return BlobReference.Content(reference.Sha256, reference.SizeBytes);
    }
}
