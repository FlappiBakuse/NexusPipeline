internal static class HistoryDatasetHarness
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [var root, var report, var receipt]) return 2;
        var allowed = Path.GetFullPath(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT") ?? throw new IOException("Fixture root required"));
        if (new[] { root, report, receipt }.Any(path => !Path.GetFullPath(path).StartsWith(allowed + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) return 2;
        var executable = Environment.ProcessPath ?? throw new IOException("Fixture executable required");
        return await OwnedFixtureProcess.RunAsync(executable, ["history-dataset", root, report], Path.GetDirectoryName(root)!, report, receipt, TimeSpan.FromMinutes(10));
    }
}
