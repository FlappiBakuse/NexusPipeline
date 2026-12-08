using System.Text;

internal static class LogOutputFixture
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [var mode, var marker, var directory]) return 2;
        using var stdout = Console.OpenStandardOutput();
        await stdout.WriteAsync("pipe-success\n"u8.ToArray()); await stdout.FlushAsync();
        Publish(marker + ".ready"); await Wait(marker + ".go");
        var path = Path.Combine(directory, "events.log");
        switch (mode)
        {
            case "append": await Append(path, "file-failure\n"); break;
            case "invalid-pipe":
                await stdout.WriteAsync(new byte[] { 255, 10 }); await stdout.FlushAsync();
                await Append(path, "file-failure\n"); break;
            case "split":
                using (var file = Open(path, FileMode.Append))
                    foreach (var value in Encoding.UTF8.GetBytes("file-中文🙂-failure\r\nfinal-tail"))
                    { await file.WriteAsync(new[] { value }); await file.FlushAsync(); await Task.Delay(40); }
                break;
            case "latest":
                path = Path.Combine(directory, "older.log"); await Append(path, "file-failure\n");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5)); break;
            case "date":
                var dated = Path.Combine(directory, DateTime.Now.ToString("yyyy-MM-dd")); Directory.CreateDirectory(dated);
                await Append(Path.Combine(dated, "run-current.log"), "file-failure\n"); break;
            case "date-tree":
                var tree = Path.Combine(directory, DateTime.Now.ToString("yyyy/MM/dd")); Directory.CreateDirectory(tree);
                await Append(Path.Combine(tree, "run-current.log"), "file-failure\n"); break;
            default: return 2;
        }
        Publish(marker + ".written"); return 37;
    }

    private static FileStream Open(string path, FileMode mode) => new(path, mode, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
    private static async Task Append(string path, string text)
    {
        using var file = Open(path, FileMode.Append); await file.WriteAsync(Encoding.UTF8.GetBytes(text)); file.Flush(true);
    }
    private static void Publish(string path)
    { File.WriteAllText(path + ".prepared", Environment.ProcessId.ToString()); File.Move(path + ".prepared", path); }
    private static async Task Wait(string path)
    {
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (!File.Exists(path))
        { if (deadline.Elapsed > TimeSpan.FromSeconds(30)) throw new IOException("file_log_fixture_deadline"); await Task.Delay(10); }
    }
}
