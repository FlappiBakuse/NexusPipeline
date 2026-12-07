using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using NexusPipeline.Extensibility.Emulation;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Emulation;

internal sealed class EmulatorInventoryFiles : IDisposable
{
    private readonly List<IDisposable> _held = [];
    private readonly Dictionary<string, EmulatorConfig> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileVersionInfo> _products = new(StringComparer.OrdinalIgnoreCase);
    private long _bytes;
    private bool _disposed;

    internal (EmulatorTool Value, ExecutionValuesInterpreterImage Image) Tool(string path)
    {
        var image = ExecutionHookImages.Capture(path, runtime: true, inputs: null);
        var physical = Identity(new(image.Identity.VolumeSerial, image.Identity.FileId));
        return (new("tool:" + Hash(path + "\n" + physical), image.Path, physical, image.Sha256, 1), image);
    }

    internal FileVersionInfo? Product(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_products.TryGetValue(path, out var previous)) return previous;
        if (!File.Exists(path)) return null;
        _held.Add(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
        var product = FileVersionInfo.GetVersionInfo(path);
        _products.Add(path, product);
        return product;
    }

    internal EmulatorConfig Config(string path, string relative)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_files.TryGetValue(path, out var previous)) return previous with { RelativePath = relative };
        using var file = new FileStream(PathGuard.Resolve(path, path), FileMode.Open, FileAccess.Read, FileShare.Read);
        if (_files.Count >= 4096 || file.Length > 2 * 1024 * 1024 || (_bytes += file.Length) > 32 * 1024 * 1024)
            throw new EmulatorException("emulator_config_size_limit");
        var bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        var physical = Identity(PhysicalObjectIdentity.Read(file.SafeFileHandle));
        var captured = new EmulatorConfig("config:" + Hash(path + "\n" + physical), relative, physical,
            Convert.ToHexStringLower(SHA256.HashData(bytes)), 1, bytes);
        _files.Add(path, captured);
        return captured;
    }

    internal string ConfigPath(EmulatorConfig config)
    {
        foreach (var (path, captured) in _files)
            if (config.Id == captured.Id && config.PhysicalId == captured.PhysicalId) return path;
        throw new EmulatorException("emulator_config_unbound");
    }

    internal static string[] ConfigFiles(string root, IReadOnlyList<string> extensions)
    {
        var pending = new Stack<(string Path, int Depth)>(); pending.Push((root, 0));
        var files = new List<string>(); var count = 0;
        while (pending.TryPop(out var item))
        {
            if (item.Depth > 16) throw new EmulatorException("emulator_config_depth_limit");
            foreach (var entry in Directory.EnumerateFileSystemEntries(item.Path))
            {
                if (++count > 16384) throw new EmulatorException("emulator_config_entry_limit");
                var path = PhysicalPathPolicy.NormalizeWithoutLinks(entry);
                if (Directory.Exists(path)) pending.Push((path, item.Depth + 1));
                else if (extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) files.Add(path);
            }
        }
        return files.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static string Identity(PhysicalObjectIdentity identity) => identity.VolumeSerial + ":" + identity.FileId;
    internal static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        for (var index = _held.Count - 1; index >= 0; index--) _held[index].Dispose();
    }
}
