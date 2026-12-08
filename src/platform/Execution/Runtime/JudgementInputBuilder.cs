using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Settings;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Execution.Judgement;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Text;
using System.Text.Json;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed class JudgementInputBuilder(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal JsonElement Read(ExecutionPlan total, StepEvidenceBinding primary, JudgementInvocation invocation,
        (string Text, bool Truncated) log)
    {
        if (total.InstanceId != instance.InstanceId.ToString("D") || total.RunId != primary.RunId.ToString("D"))
            throw new IOException("execution_judgement_input_unbound");
        var step = total.Steps.Single(item => item.StepId == primary.StepId);
        var bundle = new ExecutionJudgementInputs(instance, contracts).ReadBundle(total);
        var script = bundle.Scripts.Single(item => item.Id == step.ScriptId);
        var settings = new HostSettingsStore(database).Read();
        if (settings.Revision != total.SettingsRevision) throw new IOException("execution_judgement_settings_changed");
        var files = JudgementFileInventory.Read(step);
        var inputBytes = BoundedJson.Serialize(new
        {
            format = "nexus.execution.judgement-input", version = 1,
            identity = new { primary, invocation.OwnerId }, invocation.Generation, invocation.IsFinal,
            script, user = bundle.Users.SingleOrDefault(user => user.Id == step.UserId),
            binding = bundle.Bindings.SingleOrDefault(binding => binding.Id == step.BindingId),
            scriptDir = step.WorkingDirectory, configurations = total.ConfigurationSlots.Where(slot => slot.StepId == step.StepId).ToArray(),
            files, screenshots = Array.Empty<object>(), log = log.Text, logTruncated = log.Truncated,
            locale = settings.Values.Locale == HostLocale.ZhCn ? "zh-CN" : "en-US"
        }, Options, JudgementJson.MaximumInputBytes);
        using var document = JsonDocument.Parse(inputBytes);
        return document.RootElement.Clone();
    }

}

internal sealed class JudgementLogTail
{
    private readonly byte[] _buffer = new byte[JudgementJson.MaximumLogBytes];
    private int _next, _length;
    private long _observed;
    internal bool IsTruncated => _observed > _buffer.Length;

    internal void AppendLine(string line)
    {
        Append(JudgementJson.Utf8.GetBytes(line)); Append("\n"u8);
    }

    private void Append(ReadOnlySpan<byte> bytes)
    {
        _observed = checked(_observed + bytes.Length);
        if (bytes.Length >= _buffer.Length)
        {
            bytes[^_buffer.Length..].CopyTo(_buffer); _next = 0; _length = _buffer.Length; return;
        }
        var first = Math.Min(bytes.Length, _buffer.Length - _next);
        bytes[..first].CopyTo(_buffer.AsSpan(_next)); bytes[first..].CopyTo(_buffer);
        _next = (_next + bytes.Length) % _buffer.Length; _length = Math.Min(_buffer.Length, _length + bytes.Length);
    }

    internal string Text()
    {
        var ordered = new byte[_length];
        var start = (_next - _length + _buffer.Length) % _buffer.Length;
        var first = Math.Min(_length, _buffer.Length - start);
        _buffer.AsSpan(start, first).CopyTo(ordered); _buffer.AsSpan(0, _length - first).CopyTo(ordered.AsSpan(first));
        var skip = 0;
        while (skip < ordered.Length && (ordered[skip] & 0xc0) == 0x80) skip++;
        return JudgementJson.Utf8.GetString(ordered.AsSpan(skip));
    }
}

internal sealed record JudgementInputFile(string Root, string Path, string AbsolutePath);

internal static class JudgementFileInventory
{
    internal static IReadOnlyList<JudgementInputFile> Read(ExecutionPlanStep step)
    {
        var result = new List<JudgementInputFile>();
        long bytes = 0; var visited = 0;
        void Visit(string root, string path, string origin, int depth)
        {
            if (++visited > 4096 || depth > 128) throw new IOException("execution_judgement_inventory_limit");
            PhysicalPathPolicy.NormalizeWithoutLinks(path);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("execution_judgement_inventory_link");
            if ((attributes & FileAttributes.Directory) != 0)
            {
                foreach (var child in Directory.EnumerateFileSystemEntries(path)) Visit(root, child, origin, depth + 1);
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
