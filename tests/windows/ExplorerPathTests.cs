using NexusPipeline.Platform.Storage;
using Xunit;

namespace NexusPipeline.WindowsTests;

public sealed class ExplorerPathTests
{
    [Theory]
    [InlineData("judge.js")]
    [InlineData("judge.py")]
    [InlineData("settings.json")]
    public void ExplorerSelectsFilesWithoutExecutingThem(string name)
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "explorer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, name);
        File.WriteAllText(target, "fixture");
        var start = LocalExplorer.StartInfo(root, target, selectFile: true);
        Assert.Equal("explorer.exe", Path.GetFileName(start.FileName));
        Assert.False(start.UseShellExecute);
        Assert.Equal($"/select,\"{target}\"", start.Arguments);
        Assert.Throws<IOException>(() => LocalExplorer.StartInfo(root, Path.Combine(root, "..", name), selectFile: true));
    }
}
