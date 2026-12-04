using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Platform.Execution.Judgement;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Execution;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
internal sealed class JudgementWorkerFixture : IAsyncDisposable
{
    private readonly JudgementRunner _runner;
    private readonly List<KernelProcessIdentity> _children = [];
    private readonly JudgementWorkerInitialization _settings;
    internal JudgementWorkerInitialization Initialization => _settings;
    internal string DirectoryPath { get; }

    internal JudgementWorkerFixture(string language, string source, int timeoutSeconds = 3, int capacity = 4,
        Func<JudgementProbeRequest, CancellationToken, Task<JudgementProbeReply>>? observeProbe = null)
    {
        DirectoryPath = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "judgement-worker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DirectoryPath);
        var job = "Local\\NexusWorker-" + Guid.NewGuid().ToString("N");
        var primary = new StepEvidenceBinding(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), "binding-" + Guid.NewGuid().ToString("D"), job, Guid.NewGuid(), 1, new string('a', 64));
        _settings = new(JudgementWorkerProtocol.InitializationFormat, 1, new(primary, Guid.NewGuid()),
            language, source, JudgementWorkerProtocol.Hash(JudgementWorkerProtocol.Utf8.GetBytes(source)),
            language == "python" ? Environment.GetEnvironmentVariable("NEXUS_TEST_PYTHON_EXE")! : null,
            DirectoryPath, PhysicalObjectIdentity.Read(DirectoryPath), timeoutSeconds, capacity);
        _runner = new(_settings, observeProbe ?? ((request, token) => JudgementNativeProbes.ObserveAsync(request, token)));
    }

    internal Task StartAsync()
    {
        JudgementWorkerProtocol.Require(_settings);
        return Task.CompletedTask;
    }

    internal JudgementWorkerInvocation Invocation(long generation, bool final = false, string input = "{}")
    {
        using var parsed = JsonDocument.Parse(input);
        var element = parsed.RootElement.Clone();
        return new(JudgementWorkerProtocol.InvocationFormat, 1, _settings.Identity, generation, final, element,
            JudgementWorkerProtocol.InputHash(element));
    }

    internal async Task<JudgementWorkerExchange> InvokeAsync(long generation, bool final = false, string input = "{}")
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(_settings.InvocationTimeoutSeconds + 10));
        return await InvokeAsync(Invocation(generation, final, input), deadline.Token);
    }

    internal async Task<JudgementWorkerExchange> InvokeAsync(JudgementWorkerInvocation invocation, CancellationToken cancellation)
    {
        var exchange = await _runner.InvokeAsync(invocation, cancellation);
        _children.AddRange(exchange.InterpreterChildren);
        return exchange;
    }

    internal Task AssertExitedAsync()
    {
        foreach (var child in _children)
        {
            Assert.Equal(_settings.PythonExecutable, child.ImagePath, ignoreCase: true);
            try
            {
                using var process = Process.GetProcessById(child.ProcessId);
                Assert.True(process.HasExited || process.StartTime.ToUniversalTime() != child.CreatedAtUtc);
            }
            catch (ArgumentException) { }
        }
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await AssertExitedAsync();
}
