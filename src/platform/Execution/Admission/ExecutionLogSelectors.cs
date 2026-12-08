using System.Globalization;
using System.Text;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed record ExecutionLogDeclaration(string Root, string Relative)
{
    internal string FullPath => Path.Combine(Root, Relative.Replace('/', Path.DirectorySeparatorChar));
}

internal sealed record ExecutionLogSelector(ExecutionPlanLogTarget Target, ExecutionLogDeclaration Declaration)
{
    internal string Expand(DateTimeOffset sampledAt)
    {
        if (Target.TimeZoneId is null) return Declaration.FullPath;
        var local = TimeZoneInfo.ConvertTime(sampledAt, TimeZoneInfo.FindSystemTimeZoneById(Target.TimeZoneId));
        var result = new StringBuilder();
        for (var index = 0; index < Declaration.Relative.Length; index++)
        {
            if (Declaration.Relative[index] != '{') { result.Append(Declaration.Relative[index]); continue; }
            var end = Declaration.Relative.IndexOf('}', index + 1);
            var token = Declaration.Relative[(index + 1)..end].Replace('Y', 'y').Replace('D', 'd');
            result.Append(local.ToString(token, CultureInfo.InvariantCulture)); index = end;
        }
        var expanded = Path.GetFullPath(Path.Combine(Declaration.Root, result.ToString().Replace('/', Path.DirectorySeparatorChar)));
        ExecutionLogSelectors.RequirePath(Target.ScopePath, PhysicalPathPolicy.NormalizeSyntax(expanded.Replace("*", "x", StringComparison.Ordinal)));
        return expanded;
    }

    internal bool Potential(string path)
    {
        var relative = Path.GetRelativePath(Declaration.Root, path);
        var pattern = new StringBuilder();
        for (var index = 0; index < Declaration.Relative.Length; index++)
        {
            if (Declaration.Relative[index] != '{') { pattern.Append(Declaration.Relative[index]); continue; }
            var end = Declaration.Relative.IndexOf('}', index + 1);
            var rendered = DateTimeOffset.UnixEpoch.ToString(Declaration.Relative[(index + 1)..end].Replace('Y', 'y').Replace('D', 'd'), CultureInfo.InvariantCulture);
            pattern.Append(string.Join(Path.DirectorySeparatorChar.ToString(), rendered.Split('/', '\\').Select(_ => "*"))); index = end;
        }
        var parts = pattern.ToString().Replace('/', Path.DirectorySeparatorChar).Split(Path.DirectorySeparatorChar); var actual = relative.Split(Path.DirectorySeparatorChar);
        return parts.Length == actual.Length && parts.Zip(actual).All(pair =>
            System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pair.First, pair.Second, ignoreCase: true));
    }
}

internal static class ExecutionLogSelectors
{
    internal const int MaximumCandidates = 4096;

    internal static string ClaimPath(string root, string scope)
    {
        if (PhysicalPathPolicy.NormalizeSyntax(root) != root || PhysicalPathPolicy.NormalizeSyntax(scope) != scope ||
            !Within(root, scope)) throw Invalid();
        // Claim the first missing entry under an existing directory, including its future subtree.
        var path = scope;
        while (Path.GetDirectoryName(path) is { } parent && Within(root, parent) && FileLogCandidates.Attributes(parent) is null)
            path = parent;
        return path;
    }

    internal static string ClaimPath(ExecutionPlan plan, string scope)
    {
        // A nested registered root is also a valid upper bound for this scope.
        var root = plan.RootBindings.Where(binding => Within(binding.Path, scope))
            .MaxBy(binding => binding.Path.Length)?.Path ?? throw Invalid();
        return ClaimPath(root, scope);
    }

    private static bool Within(string root, string path) => StringComparer.OrdinalIgnoreCase.Equals(root, path) ||
        path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal static ExecutionPlanLogTarget Capture(int index, ExecutionLogDeclaration declaration)
    {
        var syntax = Parse(declaration);
        var target = new ExecutionPlanLogTarget
        {
            DeclarationIndex = index, ScopePath = syntax.Scope,
            Selector = syntax.Dynamic ? "latestMatchingFile" : Directory.Exists(syntax.Scope) ? "latestFile" : "file",
            TimeZoneId = syntax.Dates ? TimeZoneInfo.Local.Id : null
        };
        Require(target, index, declaration); return target;
    }

    internal static void Require(ExecutionPlanLogTarget target, int index, ExecutionLogDeclaration declaration)
    {
        var syntax = Parse(declaration);
        if (target.DeclarationIndex != index || target.ScopePath != syntax.Scope ||
            target.Selector is not ("file" or "latestFile" or "latestMatchingFile") ||
            (target.Selector == "latestMatchingFile") != syntax.Dynamic || syntax.Dates != (target.TimeZoneId is not null)) throw Invalid();
        if (target.TimeZoneId is not null)
        {
            try { _ = TimeZoneInfo.FindSystemTimeZoneById(target.TimeZoneId); }
            catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException) { throw Invalid(); }
        }
        _ = new ExecutionLogSelector(target, declaration).Expand(DateTimeOffset.UnixEpoch);
    }

    internal static IReadOnlyList<ExecutionLogSelector> Read(RuntimeInstance instance, ContractReader contracts, ExecutionPlan total, string stepId)
    {
        var step = total.Steps.Single(item => item.StepId == stepId);
        var bundle = new ExecutionJudgementInputs(instance, contracts).ReadBundle(total);
        var paths = NexusPipeline.Platform.Automation.BindingSourceCodec.Resolve(bundle, step).LogPaths;
        if (paths.Count != step.LogTargets.Count) throw Invalid();
        var roots = total.RootBindings.ToDictionary(item => item.RootId, item => item.Path);
        return paths.Select((path, index) =>
        {
            var declaration = Declaration(roots[path.RootId], path.Relative);
            Require(step.LogTargets[index], index, declaration);
            return new ExecutionLogSelector(step.LogTargets[index], declaration);
        }).ToArray();
    }

    internal static ExecutionLogDeclaration Declaration(string root, string relative)
    {
        if (string.IsNullOrEmpty(relative) || relative.Split('/').Any(part => part is "" or "." or "..") ||
            relative.Any(character => char.IsControl(character) || character is ':' or '\\')) throw Invalid();
        return new(PhysicalPathPolicy.NormalizeSyntax(root), relative);
    }

    private static (string Scope, bool Dynamic, bool Dates) Parse(ExecutionLogDeclaration declaration)
    {
        var normalized = declaration.Relative;
        if (declaration.FullPath.Length > 32767 || normalized.Contains('?')) throw Invalid();
        var dynamicAt = normalized.IndexOfAny(['{', '*']);
        if (normalized.IndexOf('*') is var wildcard && wildcard >= 0 && wildcard < normalized.LastIndexOf('/')) throw Invalid();
        var dates = false;
        for (var index = 0; index < normalized.Length; index++)
        {
            if (normalized[index] == '}') throw Invalid();
            if (normalized[index] != '{') continue;
            var end = normalized.IndexOf('}', index + 1);
            if (end < index + 2) throw Invalid();
            var token = normalized[(index + 1)..end];
            if (token.Contains('{') || token.Any(character => character is '\\' or ':' or '*' or '?' || char.IsControl(character))) throw Invalid();
            string expanded;
            try { expanded = DateTimeOffset.UnixEpoch.ToString(token.Replace('Y', 'y').Replace('D', 'd'), CultureInfo.InvariantCulture); }
            catch (FormatException) { throw Invalid(); }
            PhysicalPathPolicy.ValidateRelativePath(expanded); dates = true; index = end;
        }
        if (dynamicAt < 0)
        {
            var path = declaration.FullPath;
            if (PhysicalPathPolicy.NormalizeSyntax(path) != path) throw Invalid();
            return (path, false, false);
        }
        var separator = normalized.LastIndexOf('/', dynamicAt);
        var scope = separator < 0 ? declaration.Root :
            Path.Combine(declaration.Root, normalized[..separator].Replace('/', Path.DirectorySeparatorChar));
        return (PhysicalPathPolicy.NormalizeSyntax(scope), true, dates);
    }

    private static IOException Invalid() => new("execution_log_selector_unbound");
    internal static void RequirePath(string scope, string path)
    {
        if (!Path.IsPathFullyQualified(path) || path != Path.GetFullPath(path) ||
            !StringComparer.OrdinalIgnoreCase.Equals(scope, path) &&
            !path.StartsWith(scope.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new IOException("execution_log_path_outside_scope");
    }
}
