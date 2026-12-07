using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Installation;

internal sealed record InstallerDataIntent(string Format, int Version, Guid TransactionId, string Root, string Profile,
    PhysicalObjectIdentity ManagerIdentity, PhysicalObjectIdentity DirectoryIdentity, byte[] Installation, InstallerFile Seal,
    ProcessIdentity Native, ProcessIdentity Writer);

[SupportedOSPlatform("windows")]
internal sealed class InstallerDataStore(InstallerPaths paths, string profile)
{
    internal const string DirectoryName = "data-removal";
    private const string IntentName = "intent.protected";
    private static readonly byte[] Entropy = "nexus.installer.data-removal/v1/1"u8.ToArray();
    internal string DirectoryPath => PathGuard.Resolve(paths.ManagerRoot, DirectoryName);
    internal bool Exists => File.Exists(DirectoryPath) || Directory.Exists(DirectoryPath);

    internal InstallerDataIntent Create(string root, Guid transaction, InstallationIdentity identity,
        ProcessIdentity native)
    {
        InstallerRuntimeGate.RequireHeld(root);
        var self = RequireActor(native, identity);
        if (transaction == Guid.Empty || Exists) throw InstallationIdentityCodec.Invalid();
        var anchor = new InstallationAnchor(paths.ManagerRoot, paths.RegistryKey);
        var seal = anchor.ReadSealBytes();
        if (InstallationIdentityCodec.Unseal(seal, root) != identity) throw InstallationIdentityCodec.Invalid();
        var proof = InstallationAnchor.ReadFile(PathGuard.Resolve(paths.ManagerRoot, InstallationAnchor.IdentityFile));
        ExclusiveDirectory.Create(DirectoryPath);
        var intent = new InstallerDataIntent("nexus.installer.data-removal", 1, transaction, root, profile,
            PhysicalObjectIdentity.Read(paths.ManagerRoot), PhysicalObjectIdentity.Read(DirectoryPath), seal,
            proof, native, self);
        Write(intent);
        return intent;
    }

    internal InstallerDataIntent Read(string root)
    {
        var intent = ReadPending(paths);
        if (!StringComparer.OrdinalIgnoreCase.Equals(intent.Root, PathGuard.Resolve(root, root)) || intent.Profile != profile)
            throw InstallationIdentityCodec.Invalid();
        _ = InstallationIdentityCodec.Unseal(intent.Installation, root);
        return intent;
    }

    internal static InstallerDataIntent ReadPending(InstallerPaths paths)
    {
        var directory = PathGuard.Resolve(paths.ManagerRoot, DirectoryName);
        var pending = PathGuard.Resolve(directory, IntentName);
        if (!Directory.EnumerateFileSystemEntries(directory).SequenceEqual(new[] { pending }, StringComparer.OrdinalIgnoreCase))
            throw InstallationIdentityCodec.Invalid();
        var bytes = File.ReadAllBytes(pending);
        if (bytes.Length is < 1 or > 1_048_576) throw InstallationIdentityCodec.Invalid();
        using var json = StrictJson.Parse(WindowsDataProtection.Transform(bytes, Entropy, protect: false, maximumOutputBytes: 1048576));
        var intent = json.Deserialize<InstallerDataIntent>(RuntimeDocumentFile.Json) ?? throw InstallationIdentityCodec.Invalid();
        if (intent is not { Format: "nexus.installer.data-removal", Version: 1 } || intent.TransactionId == Guid.Empty ||
            PhysicalObjectIdentity.Read(paths.ManagerRoot) != intent.ManagerIdentity ||
            PhysicalObjectIdentity.Read(directory) != intent.DirectoryIdentity) throw InstallationIdentityCodec.Invalid();
        return intent;
    }

    internal void RequireStopped(InstallerDataIntent intent, ProcessIdentity native)
    {
        var identity = InstallationIdentityCodec.Unseal(intent.Installation, intent.Root);
        var self = RequireActor(native, identity);
        if (intent.Native.ImageSha256 != identity.NativeEngine.Sha256 || intent.Writer.ImageSha256 != identity.Worker.Sha256)
            throw InstallationIdentityCodec.Invalid();
        foreach (var previous in new[] { intent.Native, intent.Writer })
            if (previous != native && previous != self && WriterStopEvidence.ObserveProcess(previous) != WriterState.Stopped)
                throw new IOException("installer_data_writer_not_stopped");
    }

    internal void Claim(InstallerDataIntent intent, Guid transaction, ProcessIdentity native)
    {
        InstallerRuntimeGate.RequireHeld(intent.Root);
        RequireStopped(intent, native);
        if (transaction == Guid.Empty) throw InstallationIdentityCodec.Invalid();
        var self = ProcessIdentityReader.Read(Environment.ProcessId);
        if (intent.TransactionId != transaction || intent.Native != native || intent.Writer != self)
            Write(intent with { TransactionId = transaction, Native = native, Writer = self });
    }

    internal void Clear(InstallerDataIntent intent)
    {
        _ = Read(intent.Root);
        File.Delete(PathGuard.Resolve(DirectoryPath, IntentName));
        Directory.Delete(DirectoryPath);
    }

    private void Write(InstallerDataIntent intent) =>
        AtomicFile.Write(DirectoryPath, IntentName,
            WindowsDataProtection.Transform(RuntimeDocumentFile.Encode(intent), Entropy, protect: true, maximumOutputBytes: 1048576));

    private static ProcessIdentity RequireActor(ProcessIdentity native, InstallationIdentity identity)
    {
        InstallerRuntimeGate.RequireCaller(native);
        var self = ProcessIdentityReader.Read(Environment.ProcessId);
        if (native.ImageSha256 != identity.NativeEngine.Sha256 || self.ImageSha256 != identity.Worker.Sha256)
            throw InstallationIdentityCodec.Invalid();
        return self;
    }
}
