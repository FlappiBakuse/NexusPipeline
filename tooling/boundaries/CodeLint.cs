using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal static class CodeLint
{
    private sealed record Finding(string Path, int Line, string Rule, string Message, string Symbol);
    private sealed record BaselineEntry(string Rule, string Path, string Symbol, int Count);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        NewLine = "\n"
    };

    private static readonly string[] HostRoots = ["src/core", "src/platform", "apps", "sdk/dotnet", "tests"];
    private static readonly string[] PluginRoots = ["plugins/managed", "tests"];
    private static readonly HashSet<string> Excluded = [".git", "node_modules", "bin", "obj", "dist", "__pycache__", ".vs"];
    private static readonly Regex Allow = new(@"^lint-allow:\s*([A-Z][A-Z0-9_]+)\s+-\s+\S.*$");
    private static readonly Regex Decoration = new(@"^(?:-{6,}|={6,}|\*{6,})$");
    private static readonly Regex UnsafeSql = new(
        @"\b(?:ATTACH\s+DATABASE|journal_mode\s*=\s*['""]?PERSIST|synchronous\s*=\s*['""]?(?:FULL|2))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FullScan = new(@"\bROW_NUMBER\s*\(\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private const string Suppression = "LINT_UNJUSTIFIED_SUPPRESSION";

    internal static int Run(string[] args)
    {
        try
        {
            string? repo = null, root = null, output = null, baseline = null, updateBaseline = null;
            var strict = false;
            var semantic = args[0] == "--lint-semantic";
            var references = new List<string>();
            for (var i = 1; i < args.Length; i++)
            {
                var option = args[i];
                if (option == "--strict-debt") { strict = true; continue; }
                if (++i == args.Length || args[i].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"Missing value for {option}");
                switch (option)
                {
                    case "--repo": repo = args[i]; break;
                    case "--root": root = args[i]; break;
                    case "--output": output = args[i]; break;
                    case "--baseline": baseline = args[i]; break;
                    case "--update-baseline": updateBaseline = args[i]; break;
                    case "--reference" when semantic: references.Add(Path.GetFullPath(args[i])); break;
                    default: throw new ArgumentException($"Unknown option {option}");
                }
            }
            if (repo is not ("host" or "plugins") || root is null || !Directory.Exists(root))
                throw new ArgumentException("Expected --repo host|plugins and an existing --root");
            if (baseline is not null && updateBaseline is not null)
                throw new ArgumentException("Choose --baseline or --update-baseline");
            return Analyze(repo, Path.GetFullPath(root), output, strict, semantic, references, baseline, updateBaseline);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or BadImageFormatException or JsonException or InvalidOperationException)
        {
            Console.Error.WriteLine(error.Message);
            return 2;
        }
    }

    private static IEnumerable<string> Files(string folder, bool includeGenerated)
    {
        if (!Directory.Exists(folder)) yield break;
        foreach (var file in Directory.EnumerateFiles(folder, "*.cs").Order(StringComparer.Ordinal))
            if (includeGenerated || !Generated(file))
                yield return file;
        foreach (var child in Directory.EnumerateDirectories(folder).Order(StringComparer.Ordinal))
            if (!Excluded.Contains(Path.GetFileName(child)) && !File.GetAttributes(child).HasFlag(FileAttributes.ReparsePoint))
                foreach (var file in Files(child, includeGenerated)) yield return file;
    }

    private static bool Generated(string file) => file.EndsWith(".g.cs", StringComparison.Ordinal) ||
        file.EndsWith(".g.i.cs", StringComparison.Ordinal) || Path.GetFileName(file).Contains(".generated.");

    private static int Analyze(string repo, string root, string? output, bool strict, bool semantic,
        List<string> references, string? baseline, string? updateBaseline)
    {
        var trees = (repo == "host" ? HostRoots : PluginRoots)
            .SelectMany(folder => Files(Path.Combine(root, folder), semantic))
            .Select(file => CSharpSyntaxTree.ParseText(File.ReadAllText(file),
                new CSharpParseOptions(LanguageVersion.Preview), Path.GetRelativePath(root, file).Replace('\\', '/')))
            .ToArray();
        var analyzed = trees.Where(tree => !Generated(tree.FilePath)).ToArray();
        var errors = new List<Finding>();
        var debt = new List<Finding>();
        var semanticErrors = 0;
        var unresolvedReferenceCount = 0;
        if (semantic)
        {
            var runtime = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "").Split(Path.PathSeparator,
                StringSplitOptions.RemoveEmptyEntries);
            var metadata = references.Concat(runtime).DistinctBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .Select(path => MetadataReference.CreateFromFile(path));
            var implicitUsings = """
                global using System;
                global using System.Collections.Generic;
                global using System.IO;
                global using System.Linq;
                global using System.Net.Http;
                global using System.Threading;
                global using System.Threading.Tasks;
                """;
            if (trees.Any(tree => tree.FilePath.StartsWith("src/platform/Serialization/Protocol/", StringComparison.Ordinal)))
                implicitUsings += "\nglobal using NexusPipeline.Platform.Serialization.Protocol;";
            var globalUsings = CSharpSyntaxTree.ParseText(implicitUsings, new CSharpParseOptions(LanguageVersion.Preview));
            var compilation = CSharpCompilation.Create("NexusLint", trees.Append(globalUsings), metadata,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
            foreach (var diagnostic in compilation.GetDiagnostics().Where(item => item.Severity == DiagnosticSeverity.Error))
            {
                semanticErrors++;
                if (diagnostic.Id is "CS0012" or "CS0103" or "CS0117" or "CS0234" or "CS0246" or "CS1061" or "CS1705")
                    unresolvedReferenceCount++;
            }
            foreach (var tree in analyzed)
                new Source(tree, errors, debt).Semantic(compilation.GetSemanticModel(tree));
        }
        else
        {
            foreach (var tree in trees)
                new Source(tree, errors, debt).Syntax();
        }
        var staleBaselineCount = ApplyBaseline(semantic ? "roslyn-semantic" : "roslyn-syntax",
            baseline, updateBaseline, errors, debt);
        var failed = errors.Count > 0 || strict && debt.Count > 0;
        var json = JsonSerializer.Serialize(new
        {
            status = failed ? "FAIL" : "PASS", repo, files = analyzed.Length, errors, debt, warnings = Array.Empty<Finding>(),
            analyzedFiles = analyzed.Length, unresolvedReferenceCount, semanticErrors, staleBaselineCount
        }, JsonOptions);
        if (output is null) Console.WriteLine(json);
        else File.WriteAllText(output, json + "\n");
        return failed ? 1 : 0;
    }

    private static (string Rule, string Path, string Symbol) Key(Finding item) => (item.Rule, item.Path, item.Symbol);

    private static int ApplyBaseline(string engine, string? baseline, string? update,
        List<Finding> errors, List<Finding> debt)
    {
        var file = baseline ?? update;
        if (file is null) return 0;
        var document = baseline is not null || File.Exists(file)
            ? JsonNode.Parse(File.ReadAllText(file))?.AsObject()
            : new JsonObject { ["format"] = "nexus.lint-baseline", ["version"] = 1, ["engines"] = new JsonObject() };
        if ((string?)document?["format"] != "nexus.lint-baseline" || (int?)document?["version"] != 1 ||
            document?["engines"] is not JsonObject engines)
            throw new ArgumentException($"Unsupported lint baseline: {file}");

        var counts = debt.GroupBy(Key).ToDictionary(group => group.Key, group => group.Count());
        if (update is not null)
        {
            engines[engine] = JsonSerializer.SerializeToNode(counts
                .OrderBy(item => item.Key.Rule, StringComparer.Ordinal)
                .ThenBy(item => item.Key.Path, StringComparer.Ordinal)
                .ThenBy(item => item.Key.Symbol, StringComparer.Ordinal)
                .Select(item => new BaselineEntry(item.Key.Rule, item.Key.Path, item.Key.Symbol, item.Value)), JsonOptions);
            File.WriteAllText(file, document.ToJsonString(JsonOptions) + "\n");
            return 0;
        }

        var entries = engines[engine]?.Deserialize<BaselineEntry[]>(JsonOptions) ?? [];
        var limits = entries.ToDictionary(item => (item.Rule, item.Path, item.Symbol), item => item.Count);
        var seen = new Dictionary<(string Rule, string Path, string Symbol), int>();
        debt.RemoveAll(item =>
        {
            var key = Key(item);
            var occurrence = seen[key] = seen.GetValueOrDefault(key) + 1;
            var limit = limits.GetValueOrDefault(key);
            if (occurrence <= limit) return false;
            errors.Add(item with { Message = $"{item.Message} (exceeds lint baseline: actual {counts[key]} > baseline {limit})" });
            return true;
        });
        return limits.Count(item => counts.GetValueOrDefault(item.Key) < item.Value);
    }

    private static string Name(SyntaxNode? node) => node switch
    {
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        SimpleNameSyntax simple => simple.Identifier.ValueText,
        _ => ""
    };

    private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parentheses) expression = parentheses.Expression;
        return expression;
    }

    private sealed class Source(SyntaxTree tree, List<Finding> errors, List<Finding> debt)
    {
        private readonly SyntaxNode root = tree.GetRoot();
        private readonly HashSet<(int Line, string Rule)> allowed = [];
        private readonly bool production = !tree.FilePath.StartsWith("tests/", StringComparison.Ordinal);
        private readonly bool dotnetSdk = tree.FilePath.StartsWith("sdk/dotnet/", StringComparison.Ordinal);

        private int Line(int position) =>
            tree.GetLineSpan(new Microsoft.CodeAnalysis.Text.TextSpan(position, 0)).StartLinePosition.Line + 1;

        private string Symbol(int position)
        {
            var parts = root.FindToken(position, findInsideTrivia: true).Parent?.AncestorsAndSelf()
                .Select(node => node switch
                {
                    BaseNamespaceDeclarationSyntax ns => ns.Name.WithoutTrivia().ToString(),
                    BaseTypeDeclarationSyntax type => type.Identifier.ValueText,
                    MethodDeclarationSyntax method => method.Identifier.ValueText,
                    ConstructorDeclarationSyntax constructor => constructor.Identifier.ValueText,
                    DestructorDeclarationSyntax destructor => "~" + destructor.Identifier.ValueText,
                    LocalFunctionStatementSyntax function => function.Identifier.ValueText,
                    PropertyDeclarationSyntax property => property.Identifier.ValueText,
                    IndexerDeclarationSyntax => "this",
                    EventDeclarationSyntax member => member.Identifier.ValueText,
                    AccessorDeclarationSyntax accessor => accessor.Keyword.ValueText,
                    VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax } field => field.Identifier.ValueText,
                    EnumMemberDeclarationSyntax member => member.Identifier.ValueText,
                    DelegateDeclarationSyntax member => member.Identifier.ValueText,
                    OperatorDeclarationSyntax op => "operator " + op.OperatorToken.ValueText,
                    ConversionOperatorDeclarationSyntax op => op.ImplicitOrExplicitKeyword.ValueText + " operator " + op.Type,
                    _ => null
                }).OfType<string>().Reverse().ToArray();
            return parts is { Length: > 0 } ? string.Join(".", parts) : "<file>";
        }

        private void Add(int position, string rule, string message, bool existing = false, bool suppressible = true)
        {
            var line = Line(position);
            if (!suppressible || !(allowed.Contains((line, rule)) || allowed.Contains((line - 1, rule))))
                (existing ? debt : errors).Add(new(tree.FilePath, line, rule, message, Symbol(position)));
        }

        private void Comments(bool validate)
        {
            var pragmas = new List<SyntaxTrivia>();
            foreach (var item in root.DescendantTrivia(descendIntoTrivia: true))
            {
                if (item.IsKind(SyntaxKind.PragmaWarningDirectiveTrivia) &&
                    item.GetStructure() is PragmaWarningDirectiveTriviaSyntax pragma &&
                    pragma.DisableOrRestoreKeyword.IsKind(SyntaxKind.DisableKeyword)) pragmas.Add(item);
                if (validate && (item.IsKind(SyntaxKind.RegionDirectiveTrivia) || item.IsKind(SyntaxKind.EndRegionDirectiveTrivia)))
                    Add(item.SpanStart, "LLM_NO_NOISE_COMMENTS", "Remove region markers", suppressible: false);
                if (validate && production && !dotnetSdk &&
                    item.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia))
                    Add(item.SpanStart, "LLM_NO_INTERNAL_XML_DOC", "Use internal documentation at the domain owner", existing: false);
                if (!item.IsKind(SyntaxKind.SingleLineCommentTrivia) && !item.IsKind(SyntaxKind.MultiLineCommentTrivia)) continue;
                var value = item.ToString();
                var position = item.SpanStart;
                foreach (var raw in value.Split('\n'))
                {
                    var text = raw.Trim().Replace("\r", "");
                    if (text.StartsWith("//") || text.StartsWith("/*")) text = text[2..].TrimStart();
                    if (text.EndsWith("*/")) text = text[..^2].TrimEnd();
                    if (text.StartsWith("* ")) text = text[2..].TrimStart();
                    var match = Allow.Match(text);
                    if (match.Success) allowed.Add((Line(position), match.Groups[1].Value));
                    else if (validate && text.StartsWith("lint-allow", StringComparison.Ordinal))
                        Add(position, Suppression, "Expected lint-allow with a rule ID and reason", suppressible: false);
                    if (validate && (Decoration.IsMatch(text) || Regex.IsMatch(text, @"^#(?:end)?region\b")))
                        Add(position, "LLM_NO_NOISE_COMMENTS", "Remove region markers and decorative separators", suppressible: false);
                    position += raw.Length + 1;
                }
            }
            if (validate)
                foreach (var pragma in pragmas)
                    Add(pragma.SpanStart, Suppression, "Justify #pragma warning disable with lint-allow");
        }

        internal void Syntax()
        {
            Comments(true);
            foreach (var diagnostic in tree.GetDiagnostics().Where(item => item.Severity == DiagnosticSeverity.Error))
                Add(diagnostic.Location.SourceSpan.Start, "CSHARP_SYNTAX", diagnostic.GetMessage(), suppressible: false);
            Visit(root, 0, false);
        }

        private void Visit(SyntaxNode node, int depth, bool loop)
        {
            if (node is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax
                or AccessorDeclarationSyntax)
            {
                depth = 0;
                loop = false;
            }
            if (node is ForStatementSyntax or CommonForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax)
                loop = true;
            if (node is ForStatementSyntax or CommonForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax
                or SwitchStatementSyntax or TryStatementSyntax or ConditionalExpressionSyntax ||
                node is IfStatementSyntax { Parent: not ElseClauseSyntax })
            {
                if (++depth == 5)
                    Add(node.SpanStart, "LLM_MAX_NESTING_DEPTH", "Control flow exceeds four levels", existing: true);
            }
            if (node is AttributeSyntax attribute && Name(attribute.Name) is "SuppressMessage" or "SuppressMessageAttribute"
                or "UnconditionalSuppressMessage" or "UnconditionalSuppressMessageAttribute")
            {
                if (attribute.ArgumentList?.Arguments.Any(argument => argument.NameEquals?.Name.Identifier.ValueText == "Justification" &&
                    argument.Expression is LiteralExpressionSyntax text && !string.IsNullOrWhiteSpace(text.Token.ValueText)
                    && text.IsKind(SyntaxKind.StringLiteralExpression)) != true)
                    Add(node.SpanStart, Suppression, "Specify a nonempty SuppressMessage justification", suppressible: false);
            }
            if (!production && node is BaseTypeDeclarationSyntax type &&
                Regex.IsMatch(type.Identifier.ValueText, @"^(?:Fake|Mock|Stub|InMemory|Dummy)"))
                Add(node.SpanStart, "TEST_REAL_DEPENDENCY_PREFERRED", "Prefer a real dependency to a test double", existing: true);

            if (production) ProductionRules(node, loop);
            foreach (var child in node.ChildNodes()) Visit(child, depth, loop);
        }

        private void ProductionRules(SyntaxNode node, bool loop)
        {
            if (!dotnetSdk && node is ParameterSyntax { Default: not null } parameter &&
                (parameter.Parent?.Parent is MethodDeclarationSyntax method &&
                 !method.Modifiers.Any(SyntaxKind.OverrideKeyword) ||
                 parameter.Parent?.Parent is ConstructorDeclarationSyntax or LocalFunctionStatementSyntax or TypeDeclarationSyntax))
                Add(node.SpanStart, "LLM_NO_DEFAULT_PARAMETERS", "Explicit method or constructor argument required", existing: false);

            if (node is CatchClauseSyntax { Filter: null } caught &&
                (caught.Declaration is null || Name(caught.Declaration.Type) == "Exception") &&
                (caught.Block.Statements.Count == 0 || caught.Block.Statements is
                    [ReturnStatementSyntax { Expression.RawKind: (int)SyntaxKind.NullLiteralExpression or (int)SyntaxKind.FalseLiteralExpression }]))
                Add(node.SpanStart, "LLM_NO_SILENT_CATCH", "Handle or justify the broad catch", existing: false);

            if (node is MemberAccessExpressionSyntax member)
            {
                if (Name(member.Expression) == "FileOptions" && Name(member) == "WriteThrough")
                    Add(node.SpanStart, "PERF_NO_WRITETHROUGH_OR_FSYNC", "Justify synchronous disk durability", existing: false);
                if (Name(member.Expression) == "Registry" && Name(member) is
                    "CurrentUser" or "LocalMachine" or "ClassesRoot" or "Users" or "CurrentConfig" or "PerformanceData" or "GetValue" or "SetValue"
                    && !tree.FilePath.Split('/').Any(part => part is "Installation" or "Settings" or "Windows"))
                    Add(node.SpanStart, "PERF_NO_HOT_REGISTRY_OR_FULL_SCAN", "Keep registry access in its designated domain");
            }

            if (node is ObjectCreationExpressionSyntax creation && Name(creation.Type) == "Mutex" &&
                creation.ArgumentList?.Arguments.Any(argument =>
                    (argument.NameColon?.Name.Identifier.ValueText == "name" ||
                     argument == creation.ArgumentList.Arguments.ElementAtOrDefault(1) && argument.NameColon is null) &&
                    !argument.Expression.IsKind(SyntaxKind.NullLiteralExpression)) == true)
                Add(node.SpanStart, "PERF_NO_NAMED_MUTEX", "Justify a named system mutex", existing: false);

            var sql = node switch
            {
                LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) => literal.Token.ValueText,
                InterpolatedStringTextSyntax interpolation => interpolation.TextToken.ValueText,
                _ => ""
            };
            if (UnsafeSql.IsMatch(sql))
                Add(node.SpanStart, "PERF_NO_SQLITE_UNSAFE_PRAGMA", "Use supported SQLite durability and database boundaries");
            if (FullScan.IsMatch(sql))
                Add(node.SpanStart, "PERF_NO_HOT_REGISTRY_OR_FULL_SCAN", "Avoid ROW_NUMBER over production data");

            if (node is not InvocationExpressionSyntax call) return;
            var memberName = Name(call.Expression);
            var receiver = call.Expression is MemberAccessExpressionSyntax access ? Name(access.Expression) : "";
            var arguments = call.ArgumentList.Arguments;
            if (memberName == "Flush" && arguments.Count == 1 && arguments[0].Expression.IsKind(SyntaxKind.TrueLiteralExpression))
                Add(node.SpanStart, "PERF_NO_WRITETHROUGH_OR_FSYNC", "Justify synchronous disk durability", existing: false);
            if (receiver == "Thread" && memberName == "Sleep" ||
                receiver == "Task" && memberName == "Delay" && loop && ShortDelay(arguments))
                Add(node.SpanStart, "PERF_NO_BUSY_POLLING", "Avoid blocking or short-interval polling", existing: false);
            if (memberName == "DeepEquals" && receiver is "JsonElement" or "JsonNode" or "" &&
                arguments.Any(argument => Serialization(argument.Expression) is not null) && !arguments.Any(ExpectedValue))
                Add(node.SpanStart, "PERF_NO_ROUNDTRIP_DEEP_EQUALS", "Avoid serializing an interpreted value to compare it with its input", existing: false);
        }

        private static bool ShortDelay(SeparatedSyntaxList<ArgumentSyntax> arguments)
        {
            var delay = arguments.FirstOrDefault(argument => argument.NameColon?.Name.Identifier.ValueText is "delay" or "millisecondsDelay")
                ?? arguments.FirstOrDefault();
            if (delay is null) return false;
            var expression = Unwrap(delay.Expression);
            if (expression is LiteralExpressionSyntax literal && literal.Token.Value is int milliseconds)
                return milliseconds is >= 0 and <= 1000;
            return expression is InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax member,
                ArgumentList.Arguments: [ArgumentSyntax { Expression: LiteralExpressionSyntax amount }]
            } && Name(member.Expression) == "TimeSpan" && amount.Token.Value is IConvertible number &&
                amount.IsKind(SyntaxKind.NumericLiteralExpression) &&
                (Name(member) == "FromMilliseconds" && number.ToDouble(null) is >= 0 and <= 1000 ||
                 Name(member) == "FromSeconds" && number.ToDouble(null) is >= 0 and <= 1);
        }

        private static InvocationExpressionSyntax? Serialization(ExpressionSyntax expression) =>
            Unwrap(expression) is InvocationExpressionSyntax call &&
            Name(call.Expression) is "SerializeToElement" or "SerializeToNode" ? call : null;

        private static bool ExpectedValue(ArgumentSyntax argument)
        {
            var serialized = Serialization(argument.Expression);
            var value = serialized?.ArgumentList.Arguments.FirstOrDefault()?.Expression ?? argument.Expression;
            return Name(Unwrap(value)).TrimStart('_').StartsWith("expected", StringComparison.OrdinalIgnoreCase);
        }

        internal void Semantic(SemanticModel model)
        {
            if (!production) return;
            Comments(false);
            var path = tree.FilePath;
            var schemaHotPath = Regex.IsMatch(path, @"(?:^|/)(?:Storage|Devices|Execution|Emulation|Processes)/") ||
                Regex.IsMatch(path, @"^src/platform/(?:Automation|Configuration|Extensions|Installation|Maintenance|Notifications|Records|Scheduling|Security|Settings)/");
            var nonsecret = Regex.IsMatch(path, @"(?:^|/)(?:Judgement|Records|Media)/");
            var hashHotPath = Regex.IsMatch(path, @"(?:^|/)(?:Execution/(?:Runtime|Targets)|Processes|maa-framework)/");
            foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var name = Name(call.Expression);

                var receiver = (model.GetSymbolInfo(call).Symbol as IMethodSymbol)?.ContainingType;
                if (receiver is null) continue;
                var type = receiver.ToDisplayString();
                var ns = receiver.ContainingNamespace.ToDisplayString();
                if (ns == "Json.Schema" || ns.StartsWith("Json.Schema.", StringComparison.Ordinal) ||
                    receiver.Name == "ContractSchemas" || schemaHotPath && receiver.Name == "ContractReader")
                    Add(call.SpanStart, "PERF_NO_RUNTIME_JSON_SCHEMA", "Avoid runtime schema interpretation on internal paths", existing: false);
                if (nonsecret && type == "System.Security.Cryptography.CryptographicOperations" && name == "ZeroMemory")
                    Add(call.SpanStart, "PERF_ZEROMEMORY_PROVEN_NONSECRET", "Clear buffers containing secrets at their ownership boundary", existing: false);
                if (hashHotPath && type == "System.Security.Cryptography.SHA256")
                    Add(call.SpanStart, "PERF_SHA256_HOT_PATH_GUARD", "Avoid rehashing read-only resources on hot paths", existing: false);
            }
        }
    }
}
