using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Settings;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Execution.Judgement;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Buffers;
using System.Text;
using System.Text.Json;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed class JudgementInputBuilder(JudgementSettings settings, StepEvidenceBinding primary, long revision,
    ExecutionPlanStep step, AutomationScriptScript script, AutomationRelationsUser? user,
    AutomationRelationsBinding? binding, ExecutionPlanConfigurationSlotsItem[] configurations)
{
    internal JudgementSettings Settings { get; } = settings;
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal JsonDocument Read(NexusStateDatabase database, JudgementInvocation invocation,
        (string Text, bool Truncated) log)
    {
        var current = new HostSettingsStore(database).Read();
        if (current.Revision != revision) throw new IOException("execution_judgement_settings_changed");
        var files = JudgementFileInventory.Read(step);
        var inputBytes = BoundedJson.Serialize(new
        {
            format = "nexus.execution.judgement-input", version = 1,
            identity = new { primary, invocation.OwnerId }, invocation.Generation, invocation.IsFinal,
            script, user, binding, scriptDir = step.WorkingDirectory, configurations,
            files, screenshots = Array.Empty<object>(), log = log.Text, logTruncated = log.Truncated,
            locale = current.Values.Locale == HostLocale.ZhCn ? "zh-CN" : "en-US"
        }, Options, JudgementJson.MaximumInputBytes);
        return JsonDocument.Parse(inputBytes);
    }
}

internal sealed class JudgementLogTail
{
    private const int Limit = JudgementJson.MaximumLogBytes;
    private byte[] _buffer = [];
    private int _next, _length;
    internal bool IsTruncated { get; private set; }

    internal void AppendLine(string line)
    {
        var count = JudgementJson.Utf8.GetByteCount(line);
        var needed = Math.Min(Limit, _length + count + 1);
        var capacity = Math.Min(Limit, _buffer.Length);
        if (needed > capacity)
        {
            // Wrapping starts only after reaching the limit.
            capacity = Math.Clamp(capacity * 2, Math.Max(4096, needed), Limit);
            // A single UTF-8 scalar can straddle the physical end of the ring.
            Array.Resize(ref _buffer, capacity == Limit ? Limit + 3 : capacity);
            _next = _length;
        }
        if (count < capacity - _next)
        {
            _next += JudgementJson.Utf8.GetBytes(line, _buffer.AsSpan(_next));
            _buffer[_next++] = (byte)'\n';
            _next %= capacity;
        }
        else
        {
            var bytes = ArrayPool<byte>.Shared.Rent(count + 1);
            try
            {
                JudgementJson.Utf8.GetBytes(line, bytes);
                bytes[count] = (byte)'\n';
                var tail = bytes.AsSpan(Math.Max(0, count + 1 - Limit), Math.Min(count + 1, Limit));
                var first = Math.Min(tail.Length, Limit - _next);
                tail[..first].CopyTo(_buffer.AsSpan(_next));
                tail[first..].CopyTo(_buffer);
                _next = (_next + tail.Length) % Limit;
            }
            finally { ArrayPool<byte>.Shared.Return(bytes); }
        }
        IsTruncated |= _length + count + 1 > Limit;
        _length = needed;
    }

    internal string Text()
    {
        if (!IsTruncated) return JudgementJson.Utf8.GetString(_buffer, 0, _length);

        // Complete the scalar at the seam, then skip any partial scalar at the retention boundary.
        var seam = 0;
        while (seam < _next && (_buffer[seam] & 0xc0) == 0x80)
        {
            _buffer[Limit + seam] = _buffer[seam];
            seam++;
        }
        var start = _next;
        while (start < Limit + seam && (_buffer[start] & 0xc0) == 0x80) start++;
        var first = _buffer.AsMemory(start, Limit + seam - start);
        var second = _buffer.AsMemory(seam, _next - seam);
        if (second.IsEmpty) return JudgementJson.Utf8.GetString(first.Span);
        var count = JudgementJson.Utf8.GetCharCount(first.Span) + JudgementJson.Utf8.GetCharCount(second.Span);
        return string.Create(count, (first, second), static (text, parts) =>
        {
            var written = JudgementJson.Utf8.GetChars(parts.first.Span, text);
            JudgementJson.Utf8.GetChars(parts.second.Span, text[written..]);
        });
    }
}

internal sealed record JudgementInputFile(string Root, string Path, string AbsolutePath);

internal static class JudgementFileInventory
{
    internal static IReadOnlyList<JudgementInputFile> Read(ExecutionPlanStep step)
    {
        var result = new List<JudgementInputFile>();
        long bytes = 0; var visited = 0;
        void Visit(string root, string path, string origin, int depth, FileAttributes? enumerated = null)
        {
            if (++visited > 4096 || depth > 128) throw new IOException("execution_judgement_inventory_limit");
            // Validate the root and each directory before descent. Child names come from this enumeration.
            if (depth == 0) PhysicalPathPolicy.NormalizeWithoutLinks(path);
            FileAttributes attributes;
            try { attributes = enumerated ?? File.GetAttributes(path); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
            if (attributes == (FileAttributes)(-1)) return;
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("execution_judgement_inventory_link");
            if ((attributes & FileAttributes.Directory) != 0)
            {
                if (depth > 0) PhysicalPathPolicy.NormalizeWithoutLinks(path);
                foreach (var child in new DirectoryInfo(path).EnumerateFileSystemInfos())
                    Visit(root, child.FullName, origin, depth + 1, child.Attributes);
            }
            else
            {
                var relative = path == origin ? System.IO.Path.GetFileName(path) : System.IO.Path.GetRelativePath(origin, path).Replace('\\', '/');
                PhysicalPathPolicy.ValidateRelativePath(relative);
                bytes += Encoding.UTF8.GetByteCount(path) + Encoding.UTF8.GetByteCount(relative) + root.Length;
                if (result.Count >= 4096 || bytes > 1024 * 1024) throw new IOException("execution_judgement_inventory_limit");
                result.Add(new(root, relative, path));
            }
        }
        foreach (var configuration in step.ConfigurationTargets) Visit("configuration", configuration, configuration, 0);
        Visit("script", step.WorkingDirectory, step.WorkingDirectory, 0);
        return result.OrderBy(item => item.Root, StringComparer.Ordinal).ThenBy(item => item.Path, StringComparer.Ordinal).ToArray();
    }
}
