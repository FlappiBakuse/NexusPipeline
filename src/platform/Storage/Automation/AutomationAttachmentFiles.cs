namespace NexusPipeline.Platform.Storage.Automation;

internal static class AutomationAttachmentFiles
{
    internal static string DirectoryFor(RuntimeInstance instance) =>
        Path.Combine(new RuntimeLayout(instance).Data, "attachments");

    private static RuntimeFilePayloads Files(RuntimeInstance instance) => new(DirectoryFor(instance), ".bin");

    internal static string PathFor(RuntimeInstance instance, BlobReference reference) => Files(instance).PathFor(reference);

    internal static FileStream Open(RuntimeInstance instance, BlobReference reference) =>
        Files(instance).TryOpen(reference) ?? throw new FileNotFoundException("automation_attachment_missing");
}
