using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Installation;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
internal sealed class InstallerOwnedFixture : IDisposable
{
    internal InstallerRegistrationFixture Product { get; } = new();
    internal FileTreeScanner Scanner { get; } = new(SnapshotBudget.Default);
    internal InstallationIdentity Identity { get; }
    internal RuntimeInstance Runtime { get; }
    internal InstallerOwnedRuntime Owner => new(Product.Paths, "test");

    internal InstallerOwnedFixture(bool initialized)
    {
        Product.Begin(); Product.InstallPayload();
        Identity = Product.Owner.Register(Product.Application, Product.Transaction, null);
        Runtime = new InstanceRoot(new()).OpenExisting(Path.Combine(Product.Application, "runtime"));
        if (!initialized) return;
        using var lease = InstanceLease.Acquire(Runtime, new());
        var database = NexusStateDatabase.OpenCurrent(Runtime, lease);
        _ = RuntimeOperationRecovery.Recover(Runtime, new(), database, lease, new(Product.Application, Path.Combine(Runtime.RuntimeRoot, "extensions")));
        File.WriteAllBytes(Path.Combine(Runtime.RuntimeRoot, "user-data.bin"), "Keep owned accounts and configuration"u8.ToArray());
    }

    internal TResult Read<TResult>(Func<InstallerOwnedSource, TResult> read) => Owner.Use(Product.Application,
        InstallerRetainedFixture.Parent(), Path.Combine(Product.Root, "inspection"), read);

    public void Dispose() => Product.Dispose();
}
