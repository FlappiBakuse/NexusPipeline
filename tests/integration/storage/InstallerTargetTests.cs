using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Installation;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class InstallerTargetTests
{
    [Theory(DisplayName = "Setup Rejects A Corrupt Wrong Profile Or Unknown Target Manifest Before Creating Ownership State")]
    [InlineData("digest")]
    [InlineData("json")]
    [InlineData("extra")]
    [InlineData("generation")]
    [InlineData("path")]
    [InlineData("profile")]
    [InlineData("production")]
    public void RejectsInvalidTarget(string fault)
    {
        using var fixture = new InstallerRegistrationFixture();
        var bytes = Manifest(fixture.Root);
        if (fault == "json") bytes = "{invalid"u8.ToArray();
        if (fault is "extra" or "generation" or "path" or "production")
        {
            var json = JsonNode.Parse(bytes)!.AsObject();
            if (fault == "extra") json["unknown"] = true;
            if (fault == "generation") json["installationGeneration"] = "unknown";
            if (fault == "path") json["files"]![0]!["path"] = "../outside.exe";
            if (fault == "production") { json["sourceSha"] = null; json["sourceTreeSha"] = null; }
            bytes = Encoding.UTF8.GetBytes(json.ToJsonString());
        }
        var digest = fault == "digest" ? new string('a', 64) : InstallerIdentityFixture.Digest(bytes);
        var profile = fault == "profile" ? "unknown" : fault == "production" ? "production" : "test";
        var rejection = Record.Exception(() => InstallerTargetManifest.Read(bytes, digest, profile));
        switch (fault)
        {
            case "digest" or "profile":
                Assert.Equal("installer_ownership_unverified", Assert.IsType<IOException>(rejection).Message);
                break;
            case "production":
                Assert.Equal("update_payload_manifest_unbound", Assert.IsType<IOException>(rejection).Message);
                break;
            case "json":
                Assert.IsAssignableFrom<JsonException>(rejection);
                break;
            default:
                Assert.Equal("unsupported_or_invalid_contract", Assert.IsType<JsonException>(rejection).Message);
                break;
        }
        Assert.False(Directory.Exists(fixture.Paths.ManagerRoot));
    }

    [Fact(DisplayName = "Ordinary Protected Secret Callers Retain Their Existing Output Size Boundary")]
    public void PreservesSecretBudget()
    {
        var error = Assert.Throws<IOException>(() => WindowsDataProtection.Transform(new byte[1200000], "Controlled budget"u8.ToArray(), protect: true, maximumOutputBytes: 1048576));
        Assert.Equal("secret_protection_output_invalid", error.Message);
    }

    [Theory(DisplayName = "The Frozen Setup Target Requires Every Original Expected Installed Application File")]
    [InlineData(false)]
    [InlineData(true)]
    public void RequiresInstalledTarget(bool changed)
    {
        using var fixture = new InstallerRegistrationFixture();
        var bytes = Manifest(fixture.Root); var target = InstallerTargetManifest.Read(bytes, InstallerIdentityFixture.Digest(bytes), "test");
        var application = Path.Combine(fixture.Root, "target");
        if (changed) File.AppendAllText(Path.Combine(application, "README.md"), "Unrecognized target bytes");
        var snapshot = ApplicationTree.Capture(new(SnapshotBudget.Default), application, default);
        if (changed) Assert.Throws<IOException>(() => target.RequireInstalled(snapshot));
        else target.RequireInstalled(snapshot);
    }

    [Theory(DisplayName = "The Actual Installer Worker Refuses Bad Target Inputs Before Preparing An Installation")]
    [InlineData("digest")]
    [InlineData("schema")]
    [InlineData("missing")]
    public async Task RejectsThroughEntry(string fault)
    {
        using var fixture = new InstallerRegistrationFixture();
        var digest = fixture.Digest; var path = fixture.TargetPath;
        if (fault == "digest") digest = new('a', 64);
        if (fault == "schema")
        {
            File.WriteAllBytes(path, "{\"unknown\":true}"u8.ToArray());
            digest = InstallerIdentityFixture.Digest(File.ReadAllBytes(path));
        }
        if (fault == "missing") path += ".missing";
        var result = await fixture.Execute("installer-state", "begin", "--root", fixture.Application,
            "--transaction", fixture.Transaction.ToString("D"), "--manifest", digest, "--manifest-file", path);
        Assert.Equal(1, result.ExitCode);
        Assert.False(Directory.Exists(fixture.Application)); Assert.False(File.Exists(fixture.Pending));
    }

    private static byte[] Manifest(string root)
    {
        var target = Path.Combine(root, "target");
        ApplicationPayloadSeed.Prepare(target);
        return ApplicationPayloadSeed.Write(target);
    }
}
