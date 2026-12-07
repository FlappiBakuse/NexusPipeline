namespace NexusPipeline.Platform.Storage.Recovery;

public enum PayloadAction { Install, Upgrade, Remove }
public sealed record PayloadApplyRoots
{
    public string HostPayloadRoot { get; }
    public string ExtensionPayloadRoot { get; }

    public PayloadApplyRoots(string HostPayloadRoot, string ExtensionPayloadRoot)
    {
        this.HostPayloadRoot = PhysicalPathPolicy.NormalizeWithoutLinks(Path.TrimEndingDirectorySeparator(HostPayloadRoot));
        this.ExtensionPayloadRoot = PhysicalPathPolicy.NormalizeWithoutLinks(Path.TrimEndingDirectorySeparator(ExtensionPayloadRoot));
    }
}
