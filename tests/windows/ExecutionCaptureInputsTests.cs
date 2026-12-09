using System.Security.Cryptography;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Processes;
using Xunit;

namespace NexusPipeline.WindowsTests;

public sealed class ExecutionCaptureInputsTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("nexus-capture-").FullName;
    private const string Manifest = """
        {
          "runtimeTarget": { "name": "host" },
          "targets": {
            "host": {
              "NexusPipeline.Host/0.18.0": { "runtime": { "NexusPipeline.Host.dll": {} } },
              "Dependency/1.0.0": { "runtime": { "Dependency.dll": {} } }
            }
          }
        }
        """;

    [Fact]
    public void RenamedAppHostBindsManagedCompanionsAndDependencyHashes()
    {
        var executable = CreateAppHost();
        var files = new[] { "Dependency.dll", "NexusPipeline.Host.deps.json", "NexusPipeline.Host.dll",
            "NexusPipeline.Host.runtimeconfig.json" };
        Assert.Equal(files, RuntimeCompanionFiles.Paths(executable, "NexusPipeline.Host"));
        using var input = new PlanInputLease();
        var broker = ExecutionCaptureInputs.CaptureBroker(executable, bundled: false, input);
        Assert.Equal(files, broker.RuntimeFiles.Select(file => file.RelativePath));
        foreach (var file in broker.RuntimeFiles)
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(directory, file.RelativePath)))), file.Sha256);
        using var verification = new PlanInputLease();
        ExecutionCaptureInputs.RequireBrokerFiles(Runtime(broker), verification);
    }

    [Theory]
    [InlineData("NexusPipeline.Host.deps.json", true)]
    [InlineData("NexusPipeline.Host.runtimeconfig.json", true)]
    [InlineData("NexusPipeline.Host.dll", false)]
    [InlineData("Dependency.dll", false)]
    public void MissingOrModifiedCompanionRejectsCapture(string relative, bool missing)
    {
        var executable = CreateAppHost();
        ExecutionValuesInterpreterImage broker;
        using (var input = new PlanInputLease())
            broker = ExecutionCaptureInputs.CaptureBroker(executable, bundled: false, input);
        var companion = Path.Combine(directory, relative);
        if (missing) File.Delete(companion);
        else File.WriteAllText(companion, "changed");
        using var verification = new PlanInputLease();
        var error = Assert.Throws<IOException>(() =>
            ExecutionCaptureInputs.RequireBrokerFiles(Runtime(broker), verification));
        Assert.Equal(ExecutionCaptureInputs.Unbound, error.Message);
        if (!missing) return;
        using var admission = new PlanInputLease();
        error = Assert.Throws<IOException>(() => ExecutionCaptureInputs.CaptureBroker(executable, bundled: false, admission));
        Assert.Equal(ExecutionCaptureInputs.Unbound, error.Message);
    }

    private string CreateAppHost()
    {
        var executable = Path.Combine(directory, "NexusPipeline.exe");
        File.WriteAllText(executable, "apphost");
        File.WriteAllText(Path.Combine(directory, "NexusPipeline.Host.deps.json"), Manifest);
        File.WriteAllText(Path.Combine(directory, "NexusPipeline.Host.runtimeconfig.json"), "{}");
        File.WriteAllText(Path.Combine(directory, "NexusPipeline.Host.dll"), "managed");
        File.WriteAllText(Path.Combine(directory, "Dependency.dll"), "library");
        return executable;
    }

    private static ExecutionPlanCaptureRuntime Runtime(ExecutionValuesInterpreterImage broker) => new()
    {
        Broker = broker, TimeoutMilliseconds = ExecutionCaptureInputs.TimeoutMilliseconds,
        MaximumPngBytes = ExecutionCaptureInputs.MaximumPngBytes, MaximumFramesPerStep = 1
    };

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
