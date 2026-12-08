using NexusPipeline.Extensibility.Execution;

internal static class ExecutionProviderFixture
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [var mode, var marker]) return 94;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var channel = await ExecutionProviderChannel.ConnectAsync(Console.OpenStandardInput(), deadline.Token);
        var staging = marker + ".prepared";
        await File.WriteAllTextAsync(staging, Environment.ProcessId + "\\n" + Environment.CurrentDirectory, deadline.Token);
        File.Move(staging, marker, overwrite: true);
        await Console.Out.WriteLineAsync("provider-native-stdout");
        await Console.Out.FlushAsync();
        await channel.PublishProgressAsync("actual-worker-running", deadline.Token);
        if (mode != "wait") return 94;
        await Task.Delay(Timeout.InfiniteTimeSpan, deadline.Token);
        return 0;
    }
}
