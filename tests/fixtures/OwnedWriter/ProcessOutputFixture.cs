using System.Diagnostics;
using System.Text;

internal static class ProcessOutputFixture
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is ["configuration-checkpoint", var progressMarker, var progressConfiguration])
        {
            OwnedFixtureEvidence.RequirePath(progressMarker); OwnedFixtureEvidence.RequirePath(progressConfiguration);
            var document = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(progressConfiguration))!.AsObject();
            var checkpoint = document["checkpoint"]?.GetValue<int>() ?? 0;
            await File.AppendAllTextAsync(progressMarker, checkpoint + "\n");
            document["checkpoint"] = checkpoint + 1;
            await File.WriteAllTextAsync(progressConfiguration, document.ToJsonString());
            if (checkpoint > 0) await Console.OpenStandardOutput().WriteAsync("done\n"u8.ToArray());
            return 0;
        }
        if (args is ["bettergi-restart", var restartConfiguration, var restartLog])
            return await BetterGiRetryOutput.RunAsync(restartConfiguration, restartLog);
        if (args is ["bettergi-mail-failed", var mailConfiguration, var mailLog])
            return await BetterGiOutput.RunAsync(mailConfiguration, mailLog);
        if (args is not [var mode, var marker]) return 2;
        if (mode is "family-root" or "family-child")
        {
            var next = mode == "family-root" ? "family-child" : "family-writer";
            using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            {
                ArgumentList = { "process-output", next, marker },
                UseShellExecute = false,
                CreateNoWindow = true
            });
            return child is null ? 3 : 0;
        }
        if (mode == "family-writer")
        {
            while (!File.Exists(marker + ".release"))
            {
                await File.AppendAllTextAsync(marker, "write\n");
                await Task.Delay(25);
            }
            return 0;
        }
        File.WriteAllText(marker, Environment.ProcessId.ToString(), new UTF8Encoding(false));
        using var output = Console.OpenStandardOutput();
        using var error = Console.OpenStandardError();
        if (mode == "quiet") return 0;
        if (mode == "child-root")
        {
            InheritedOutputChild.Start(Environment.ProcessPath!, marker + ".child");
            var deadline = Stopwatch.StartNew();
            while (!File.Exists(marker + ".child.output-ready"))
            {
                if (deadline.Elapsed > TimeSpan.FromSeconds(10)) return 3;
                await Task.Delay(10);
            }
            await output.WriteAsync(Encoding.UTF8.GetBytes("root-tail"));
            return 0;
        }
        if (mode == "wait")
        {
            await output.WriteAsync(Encoding.UTF8.GetBytes("ready\n"));
            await output.FlushAsync();
            File.WriteAllText(marker + ".output-ready.prepared", Environment.ProcessId.ToString(), new UTF8Encoding(false));
            File.Move(marker + ".output-ready.prepared", marker + ".output-ready", overwrite: true);
            await Task.Delay(Timeout.InfiniteTimeSpan);
            return 0;
        }
        if (mode != "tail") return 2;
        if (Console.Read() != -1) return 4;
        await Task.WhenAll(output.WriteAsync(Encoding.UTF8.GetBytes("ready\n中文尾行")).AsTask(),
            error.WriteAsync(Encoding.UTF8.GetBytes("error\n错误尾行")).AsTask());
        await output.FlushAsync(); await error.FlushAsync();
        return 37;
    }
}
