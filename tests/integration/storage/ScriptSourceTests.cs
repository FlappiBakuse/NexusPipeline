using System.Text.Json;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Extensions;
using Xunit;

namespace NexusPipeline.StorageTests;

public sealed class ScriptSourceTests
{
    [Fact]
    public void HoldsReadBytes()
    {
        using var fixture = new ProjectSourceFixture();
        fixture.Write("account.json", "{\"name\":\"账号\"}"u8.ToArray());
        using var source = new ScriptSourceDirectory(fixture.Path, fixture.Catalog.Resources, () => { }, default, null);
        using var listing = JsonDocument.Parse(source.List(""));
        Assert.Contains(listing.RootElement.EnumerateArray(), item => item.GetProperty("name").GetString() == "account.json");
        Assert.Equal("{\"name\":\"账号\"}", source.Read("account.json"));
        Assert.Throws<IOException>(() => fixture.Write("account.json", "{}"u8.ToArray()));
        source.RequireCurrent(); source.Dispose();
        fixture.Write("account.json", "{}"u8.ToArray());
    }

    [Theory]
    [InlineData("../outside.json", "unsupported_filesystem_component")]
    [InlineData("D:/outside.json", "unsupported_snapshot_relative_path")]
    [InlineData("account.json:stream", "unsupported_snapshot_relative_path")]
    [InlineData("config\\account.json", "unsupported_snapshot_relative_path")]
    [InlineData("ACCOUNT.JSON", "script_source_changed")]
    [InlineData("", "unsupported_filesystem_component")]
    public void RejectsForeignPaths(string path, string code)
    {
        using var fixture = new ProjectSourceFixture(); fixture.Write("account.json", "{}"u8.ToArray());
        using var source = new ScriptSourceDirectory(fixture.Path, fixture.Catalog.Resources, () => { }, default, null);
        Assert.Equal("{}", source.Read("account.json"));
        Assert.Equal(code, Assert.Throws<IOException>(() => source.Read(path)).Message);
        source.RequireCurrent();
        Assert.Equal("{}", File.ReadAllText(Path.Combine(fixture.Path, "account.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DetectsChangedCandidates(bool missing)
    {
        using var fixture = new ProjectSourceFixture();
        using var source = new ScriptSourceDirectory(fixture.Path, fixture.Catalog.Resources, () => { }, default, null);
        Assert.NotNull(source.List(missing ? "new" : ""));
        if (missing) Directory.CreateDirectory(Path.Combine(fixture.Path, "new"));
        else fixture.Write("new.json", "{}"u8.ToArray());
        Assert.Throws<IOException>(source.RequireCurrent);
    }

    [Fact]
    public void CancelsAndReleases()
    {
        using var fixture = new ProjectSourceFixture(); fixture.Write("account.json", "{}"u8.ToArray());
        using var cancellation = new CancellationTokenSource();
        using var source = new ScriptSourceDirectory(fixture.Path, fixture.Catalog.Resources, () => { }, cancellation.Token, null);
        Assert.Equal("{}", source.Read("account.json")); cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => source.List("")); source.Dispose();
        fixture.Write("account.json", "{\"changed\":true}"u8.ToArray());
    }

    [Fact]
    public async Task ReleasesDiscoveryClaimsWhileDirectoryEnumerationIsStalled()
    {
        using var fixture = new ProjectSourceFixture();
        using var deadline = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IEnumerable<string> Enumerate(string path)
        {
            entered.SetResult();
            release.Task.GetAwaiter().GetResult();
            return Directory.EnumerateFileSystemEntries(path);
        }
        const string code = "globalThis.nexusDiscoverScript = () => JSON.parse(nexusListSource(''));";
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(code)));
        var script = new BoundedTaskScript(code, digest);
        var discovery = Task.Run(() =>
        {
            using var source = new ScriptSourceDirectory(fixture.Path, fixture.Catalog.Resources, () => { },
                deadline.Token, null, Enumerate);
            return script.Discover("{}"u8.ToArray(), deadline.Token, source.List, source.Read);
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var claims = PhysicalResourceAdmission.Read(fixture.Path, ResourceClaimMode.Mutation, includeDescendants: false);
            Assert.Null(fixture.Catalog.Resources.TryAcquire(Guid.NewGuid(), claims).Lease);
            deadline.CancelAfter(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await discovery.WaitAsync(TimeSpan.FromSeconds(5)));
            using var recovered = fixture.Catalog.Resources.TryAcquire(Guid.NewGuid(), claims).Lease;
            Assert.NotNull(recovered);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public void EndDiscoveryDeadlinePreservesCallerCancellationAfterDiscovery()
    {
        using var fixture = new ProjectSourceFixture(); fixture.Write("account.json", "{}"u8.ToArray());
        using var caller = new CancellationTokenSource();
        using var discovery = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
        using var source = new ScriptSourceDirectory(fixture.Path, fixture.Catalog.Resources, () => { }, discovery.Token, null);
        Assert.Equal("{}", source.Read("account.json"));
        source.EndDiscoveryDeadline(caller.Token);
        discovery.Cancel();
        source.RequireCurrent();
        caller.Cancel();
        Assert.Throws<OperationCanceledException>(source.RequireCurrent);
    }

    [Fact]
    public void BoundsFileInput()
    {
        using var fixture = new ProjectSourceFixture(); fixture.Write("large.json", new byte[8 * 1024 * 1024 + 1]);
        using var source = new ScriptSourceDirectory(fixture.Path, fixture.Catalog.Resources, () => { }, default, null);
        Assert.Equal("script_source_limit", Assert.Throws<IOException>(() => source.Read("large.json")).Message);
        fixture.Write("large.json", "{}"u8.ToArray());
    }
}
