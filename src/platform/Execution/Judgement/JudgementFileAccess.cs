using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution.Judgement;

[SupportedOSPlatform("windows")]
internal sealed class JudgementFileAccess
{
    internal const int MaximumFileBytes = 2 * 1024 * 1024;
    private readonly string _scriptDirectory;
    private readonly string[] _configurationTargets;
    private readonly CancellationToken _cancellation;
    private readonly bool _enabled;
    internal JsonElement Files { get; }

    internal JudgementFileAccess(JudgementSettings settings, JsonElement input, CancellationToken cancellation)
    {
        _scriptDirectory = settings.WorkingDirectory; _cancellation = cancellation;
        _enabled = input.TryGetProperty("format", out var format) && format.GetString() == "nexus.execution.judgement-input" &&
            input.TryGetProperty("scriptDir", out var directory) && directory.GetString() == _scriptDirectory &&
            input.TryGetProperty("configurations", out var configurations) && configurations.ValueKind == JsonValueKind.Array &&
            configurations.GetArrayLength() <= 64 && input.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array && files.GetArrayLength() <= 4096;
        _configurationTargets = _enabled ? input.GetProperty("configurations").EnumerateArray()
            .Select(slot => PhysicalPathPolicy.NormalizeWithoutLinks(slot.GetProperty("targetPath").GetString()!)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : [];
        Files = _enabled ? input.GetProperty("files") : JsonSerializer.SerializeToElement(Array.Empty<object>());
    }

    internal string? ReadText(string requested)
    {
        if (!_enabled) return null;
        try
        {
            _cancellation.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(requested)) PhysicalPathPolicy.ValidateRelativePath(requested);
            var path = Path.GetFullPath(requested, _scriptDirectory);
            var root = Within(_scriptDirectory, path) ? _scriptDirectory : _configurationTargets.FirstOrDefault(root => Within(root, path));
            if (root is null) return null;
            path = PathGuard.Resolve(root, path);
            using var input = File.OpenRead(path);
            PhysicalObjectIdentity.RequireSingleLink(input.SafeFileHandle);
            if (input.Length > MaximumFileBytes) return null;
            using var reader = new StreamReader(input, JudgementJson.Utf8, detectEncodingFromByteOrderMarks: true);
            var text = reader.ReadToEnd(); _cancellation.ThrowIfCancellationRequested(); return text;
        }
        catch (Exception error) when (Unavailable(error)) { return null; }
    }

    internal bool WriteText(string relative, string text)
    {
        if (!_enabled) return false;
        try
        {
            _cancellation.ThrowIfCancellationRequested();
            if (JudgementJson.Utf8.GetByteCount(text) > MaximumFileBytes) return false;
            PhysicalPathPolicy.ValidateRelativePath(relative);
            if (relative.Split('/').Length > 128) return false;
            var path = PathGuard.Resolve(_scriptDirectory, relative);
            if (path.Equals(_scriptDirectory, StringComparison.OrdinalIgnoreCase)) return false;
            RequireWritable(path);
            var parent = Path.GetDirectoryName(path)!;
            var components = Path.GetRelativePath(_scriptDirectory, parent).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            var current = _scriptDirectory;
            foreach (var component in components.Where(component => component != "."))
            {
                _cancellation.ThrowIfCancellationRequested();
                current = PathGuard.Resolve(_scriptDirectory, Path.Combine(current, component));
                if (Directory.Exists(current)) continue;
                RequireWritable(current);
                Directory.CreateDirectory(current);
            }
            var bytes = JudgementJson.Utf8.GetBytes(text);
            _cancellation.ThrowIfCancellationRequested();
            AtomicFile.Write(_scriptDirectory, path, bytes);
            return true;
        }
        catch (Exception error) when (Unavailable(error)) { return false; }
    }

    private void RequireWritable(string path)
    {
        if (_configurationTargets.Any(root => Within(root, path) || Within(path, root)))
            throw new IOException("judgement_configuration_write_rejected");
        if (File.Exists(path)) PhysicalObjectIdentity.RequireSingleLink(path);
    }

    private static bool Within(string root, string path) => path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    private static bool Unavailable(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentException or JsonException;

}
