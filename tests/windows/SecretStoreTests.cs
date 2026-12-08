using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using NexusPipeline.Platform.Security;

namespace NexusPipeline.WindowsTests;

public sealed class SecretStoreTests
{
    private const string Canary = "persistent-secret-fixture-canary-018";

    [Fact(DisplayName = "Persisted Secret Survives Store And Process Restart Without Plaintext Files")]
    public async Task SurvivesProcessRestart()
    {
        var fixture = Create();
        using var value = new SecretValue(Canary);
        var accepted = await fixture.Store.ApplyAsync(Guid.NewGuid(), fixture.Key, 0, SecretDisposition.Set, value, default);
        Assert.True(accepted.IsConfigured && accepted.IsReadable);
        var reopened = NexusStateDatabase.OpenExisting(fixture.Instance, Path.Combine(fixture.Root, "diagnostics"), null, null);
        using var material = await new SecretFieldStore(fixture.Instance, reopened, null).ReadAsync(fixture.Key, default);
        material.Use(chars => Assert.True(chars.SequenceEqual(Canary)));
        var input = Path.Combine(fixture.Root, "read-input.json");
        var report = Path.Combine(fixture.Root, "read-report.json");
        var owned = Path.Combine(fixture.Root, "owned-process.json");
        File.WriteAllBytes(input, JsonSerializer.SerializeToUtf8Bytes(new { root = fixture.Instance.RuntimeRoot,
            subjectId = fixture.Key.SubjectId, instanceId = fixture.Instance.InstanceId, attemptId = Guid.NewGuid() }));
        var executable = Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE") ?? throw new IOException("Missing fixture executable");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "secret-store-read-harness", input, report, owned }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(deadline.Token);
        Assert.Equal(0, process.ExitCode);
        using var observed = JsonDocument.Parse(File.ReadAllBytes(owned));
        Assert.True(observed.RootElement.GetProperty("attributionComplete").GetBoolean());
        Assert.True(observed.RootElement.GetProperty("allProcessesStopped").GetBoolean());
        var utf8 = Encoding.UTF8.GetBytes(Canary);
        var utf16 = Encoding.Unicode.GetBytes(Canary);
        foreach (var path in Directory.EnumerateFiles(fixture.Instance.RuntimeRoot, "*", SearchOption.AllDirectories))
        {
            var bytes = File.ReadAllBytes(path);
            Assert.True(bytes.AsSpan().IndexOf(utf8) < 0 && bytes.AsSpan().IndexOf(utf16) < 0);
        }
    }

    [Fact]
    public async Task RotationRetainsThePriorCiphertextUntilTheNewPayloadIsPrepared()
    {
        var fixture = Create();
        using var before = new SecretValue(Canary);
        var original = await fixture.Store.ApplyAsync(Guid.NewGuid(), fixture.Key, 0, SecretDisposition.Set, before, default);
        var originalFile = Assert.Single(CipherPaths(fixture.Instance.RuntimeRoot));
        byte[]? candidate = null;
        var operation = Guid.NewGuid();
        var observer = new PreparationObserver((point, id) =>
        {
            Assert.Equal(operation, id);
            if (point != SecretPreparationPoint.CiphertextFlushed) return;
            var newPath = Assert.Single(CipherPaths(fixture.Instance.RuntimeRoot), path => path != originalFile);
            candidate = File.ReadAllBytes(newPath);
            Assert.NotEmpty(candidate);
            Assert.True(File.Exists(originalFile));
            Assert.Equal(original, fixture.Store.GetStateAsync(fixture.Key, default).GetAwaiter().GetResult());
        });
        var database = NexusStateDatabase.OpenExisting(fixture.Instance, Path.Combine(fixture.Root, "diagnostics"), null, null);
        var rotating = new SecretFieldStore(fixture.Instance, database, observer);
        using var after = new SecretValue("rotated-fixture");
        var result = await rotating.ApplyAsync(operation, fixture.Key, 1, SecretDisposition.Set, after, default);
        Assert.NotEqual(original.SecretId, result.SecretId);
        Assert.False(File.Exists(originalFile));
        Assert.NotNull(candidate);
        Assert.Equal(candidate, File.ReadAllBytes(Assert.Single(CipherPaths(fixture.Instance.RuntimeRoot))));
        using var readable = await rotating.ReadAsync(fixture.Key, default);
        readable.Use(chars => Assert.True(chars.SequenceEqual("rotated-fixture")));
    }

    private sealed class PreparationObserver(Action<SecretPreparationPoint, Guid> reached) : ISecretPreparationObserver
    {
        public void Reached(SecretPreparationPoint point, Guid operationId) => reached(point, operationId);
    }

    private sealed record Fixture(string Root, RuntimeInstance Instance, SecretFieldStore Store, SecretFieldKey Key);
    private static Fixture Create()
    {
        var parent = Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT") ?? throw new IOException("Missing external fixture root");
        var root = Path.Combine(parent, "secret-store-" + Guid.NewGuid().ToString("N"));
        var instance = new InstanceRoot(new ContractReader()).OpenOrCreate(Path.Combine(root, "runtime"));
        return new(root, instance, new(instance, NexusStateDatabase.CreateFresh(instance, null), null), new("fixture-extension", Guid.NewGuid(), "credential"));
    }
    private static string[] CipherPaths(string root) =>
        Directory.GetFiles(Path.Combine(root, "secrets"), "????????-????-????-????-????????????.dpapi");

    private static string[] CipherFiles(string root) => CipherPaths(root)
        .Order(StringComparer.Ordinal).Select(path => Path.GetFileName(path) + ":" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();
}
