using System.Collections.Immutable;
using System.Text;
using NexusPipeline.Core.Automation;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Automation;

internal sealed record JudgementDocument(AutomationJudgementLanguage Language, ImmutableArray<string> SuccessKeywords,
    ImmutableArray<string> FailureKeywords, string? JudgementScriptPath)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal const int MaximumBytes = 262_148;

    internal static bool IsFileName(string name) => RuntimeFileNames.IsLeaf(name) && Path.GetExtension(name) is ".js" or ".py";

    internal bool ValidPath(Guid scriptId) => Language == AutomationJudgementLanguage.Keywords
        ? JudgementScriptPath is null
        : Language is AutomationJudgementLanguage.JavaScript or AutomationJudgementLanguage.Python &&
          JudgementScriptPath is { } name && IsFileName(name) && Path.GetExtension(name) == Extension(Language) && OwnedBy(name, scriptId);

    internal static string Decode(byte[] bytes)
    {
        if (bytes.Length > MaximumBytes) throw new IOException("automation_judgement_source_too_large");
        var source = Utf8.GetString(bytes);
        if (source.Length > 65536 || string.IsNullOrWhiteSpace(source)) throw new IOException("automation_judgement_source_invalid");
        return source;
    }

    internal static string FileName(AutomationScript script, bool fullId)
    {
        var id = script.Id.ToString("N");
        return RuntimeFileNames.DisplayPrefix(script.Name) + "_" + (fullId ? id : id[..8]) + Extension(script.Judgement.Language);
    }

    internal static byte[] Encode(string source) => Utf8.GetBytes(source);

    private static bool OwnedBy(string filename, Guid scriptId)
    {
        var stem = Path.GetFileNameWithoutExtension(filename);
        var id = scriptId.ToString("N");
        return stem.EndsWith("_" + id[..8], StringComparison.Ordinal) || stem.EndsWith("_" + id, StringComparison.Ordinal);
    }

    private static string Extension(AutomationJudgementLanguage language) => language switch
    {
        AutomationJudgementLanguage.JavaScript => ".js",
        AutomationJudgementLanguage.Python => ".py",
        _ => throw new IOException("automation_judgement_language_invalid")
    };
}
