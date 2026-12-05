using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Records;

public sealed record RunDiagnostic(DateTimeOffset RecordedAt, string StepId, Guid? UserId,
    string Phase, string ReasonCode, string ExceptionType)
{
    public Guid? ResourceJournalId { get; init; }
}

internal sealed class RunDiagnosticStore(RuntimeInstance instance, NexusStateDatabase database)
{
    private const int MaximumFileBytes = 128 * 4096;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record Document(string Format, int Version, Guid? RunId, Guid JournalId, RunDiagnostic Diagnostic);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    internal void Record(Guid journal, string step, Guid? user, string phase, string reason, Exception error, Guid? resourceJournalId)
    {
        if (journal == Guid.Empty || resourceJournalId == Guid.Empty || step.Length is < 1 or > 120 || reason.Length is < 1 or > 120 || phase.Length is < 1 or > 40)
            throw new ArgumentException("run_diagnostic_invalid");
        lock (database)
        {
            var run = RunFileLocation.FromJournal(instance, database, new ContractReader(), journal);
            var document = new Document("nexus.run.diagnostic", 1, run?.RunId, journal,
                new(DateTimeOffset.UtcNow, step, user, phase, reason, error.GetType().Name) { ResourceJournalId = resourceJournalId });
            var line = JsonSerializer.Serialize(document, Json);
            if (run is null)
            {
                new RuntimeDiagnosticLog(instance, maintenance: false).Append(line, newLine: true);
                return;
            }
            Directory.CreateDirectory(run.Directory);
            var path = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(run.Directory, "diagnostics.jsonl"));
            using var output = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 65536);
            if (output.Length + Utf8.GetByteCount(line) + 1 > MaximumFileBytes) return;
            using var writer = new StreamWriter(output, Utf8) { NewLine = "\n" };
            writer.WriteLine(line);
        }
    }

    internal IReadOnlyList<RunDiagnostic> Read(IEnumerable<Guid> journals)
    {
        var result = new List<RunDiagnostic>();
        var expected = journals.ToHashSet();
        lock (database)
            foreach (var run in expected.Select(journal => RunFileLocation.FromJournal(instance, database, new ContractReader(), journal))
                .OfType<RunFileLocation>().DistinctBy(item => item.RunId))
            {
                var path = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(run.Directory, "diagnostics.jsonl"));
                if (!File.Exists(path)) continue;
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (input.Length > MaximumFileBytes) throw new IOException("run_diagnostic_size_invalid");
                using var reader = new StreamReader(input, Utf8);
                while (reader.ReadLine() is { } line)
                {
                    var document = JsonSerializer.Deserialize<Document>(line, Json) ?? throw new IOException("run_diagnostic_invalid");
                    if (document.Format != "nexus.run.diagnostic" || document.Version != 1 || document.RunId != run.RunId || document.JournalId == Guid.Empty ||
                        document.Diagnostic is not { StepId.Length: >= 1 and <= 120, Phase.Length: >= 1 and <= 40,
                            ReasonCode.Length: >= 1 and <= 120, ExceptionType.Length: >= 1 and <= 160 } diagnostic ||
                        diagnostic.UserId == Guid.Empty || diagnostic.ResourceJournalId == Guid.Empty || diagnostic.RecordedAt.Offset != TimeSpan.Zero)
                        throw new IOException("run_diagnostic_invalid");
                    if (expected.Contains(document.JournalId)) result.Add(diagnostic);
                }
            }
        return result.OrderBy(item => item.RecordedAt).TakeLast(128).ToArray();
    }
}
