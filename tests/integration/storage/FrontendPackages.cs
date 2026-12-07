using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.Versioning;
using NexusPipeline.Core.Extensions;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
internal sealed class FrontendPackages : IDisposable
{
    private readonly ExtensionCatalogFixture _catalog;
    private readonly BoundPackageFixture[] _packages;

    internal FrontendPackages(ExtensionCatalogFixture catalog, IReadOnlyList<BuiltExtensionInputs> inputs, BoundPackageFixture? controlled = null)
    {
        _catalog = catalog;
        _packages = inputs.Select(input => new BoundPackageFixture(input.Archive, input.Manifest,
            input.ManifestBytes, catalog, ExtensionStoreChannel.Stable)).Concat(controlled is null ? [] : new[] { controlled }).ToArray();
    }

    internal void Publish()
    {
        var entries = _packages.Select(package => {
            var entry = JsonNode.Parse(package.Signed().Catalog)!["entries"]![0]!.DeepClone();
            entry["artifact"]!["url"] = new Uri(ExtensionCatalogFixture.Artifacts,
                entry["artifactName"]!.GetValue<string>() + "/" + entry["artifactName"]!.GetValue<string>() +
                "-" + entry["packageVersion"]!.GetValue<string>() + ".zip").AbsoluteUri;
            return entry;
        }).ToArray();
        var signed = _catalog.Signed(edit: document => document["entries"] = new JsonArray(entries));
        _ = _catalog.Store.Accept(Guid.NewGuid(), "local", _catalog.Verify(signed));
    }

    internal void WriteBundle(string directory)
    {
        Directory.CreateDirectory(directory);
        var catalog = _catalog.Store.ReadCached(ExtensionStoreChannel.Stable) ?? throw new IOException("bundle_catalog_missing");
        File.WriteAllBytes(Path.Combine(directory, "index.json"), catalog.PointerBytes());
        File.WriteAllBytes(Path.Combine(directory, "catalog.json"), catalog.CatalogBytes());
        File.WriteAllBytes(Path.Combine(directory, "catalog.sig.json"), catalog.SignatureBytes());
        foreach (var package in _packages)
        {
            using var manifest = JsonDocument.Parse(package.ManifestBytes);
            File.Copy(package.Archive, Path.Combine(directory, manifest.RootElement.GetProperty("artifactName").GetString()! + "-" +
                manifest.RootElement.GetProperty("packageVersion").GetString()! + ".zip"));
        }
    }

    internal void WriteDefaults(string directory)
    {
        var catalog = _catalog.Store.ReadCached(ExtensionStoreChannel.Stable) ?? throw new IOException("bundle_catalog_missing");
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, "index.json"), catalog.PointerBytes());
        File.WriteAllBytes(Path.Combine(directory, "catalog.json"), catalog.CatalogBytes());
        File.WriteAllBytes(Path.Combine(directory, "catalog.sig.json"), catalog.SignatureBytes());
        var ids = new List<string>();
        foreach (var package in _packages)
        {
            using var manifest = JsonDocument.Parse(package.ManifestBytes);
            var root = manifest.RootElement;
            var id = root.GetProperty("extensionId").GetString()!;
            if (id is not ("emulator-support" or "live-screenshot")) continue;
            ids.Add(id);
            File.Copy(package.Archive, Path.Combine(directory, root.GetProperty("artifactName").GetString()! + "-" +
                root.GetProperty("packageVersion").GetString()! + ".zip"));
        }
        File.WriteAllBytes(Path.Combine(directory, "selection.json"), JsonSerializer.SerializeToUtf8Bytes(new
            { format = "nexus.extensions.initial-selection", version = 1, extensionIds = ids.Order(StringComparer.Ordinal).ToArray() }));
    }

    public void Dispose() { foreach (var package in _packages) package.Dispose(); }
}
