"""Report shared source, structure and Python lint findings."""
import argparse
import ast
from collections import Counter
import io
import json
import os
from pathlib import Path
import re
import sys
import tokenize
import xml.etree.ElementTree as ET

FRONTEND = {".ts", ".tsx", ".vue", ".js", ".mjs", ".cjs"}
SOURCE = FRONTEND | {".cs", ".py"}
SKIP = {".git", "node_modules", "bin", "obj", "dist", "__pycache__", ".vs"}
ALLOW = re.compile(r"lint-allow:\s*([A-Z][A-Z0-9_]+)\s+-\s+(\S.*)")
DECORATION = re.compile(r"(?:-{6,}|={6,}|\*{6,})")
DIRECTIVE = re.compile(r"^(?:noqa\b|pragma:\s*no cover\b|@ts-(?:ignore|expect-error)\b|pragma\s+warning\s+disable\b)")
PACKAGE = re.compile(r"(?:Moq|NSubstitute|FakeItEasy|JustMock)(?:\..+)?", re.I)
PARTIAL = re.compile(r"\bpartial\s+(?:class|struct|interface|record(?:\s+(?:class|struct))?)\s+(\w+)")
# The native parsers handle language-specific rules. This pass recognizes comments and
# strings for the dependency-free gate, including multiline strings and Vue comments.
TOKENS = re.compile(
    r'(?P<comment>//[^\n]*|/\*[\s\S]*?\*/|<!--[\s\S]*?-->|^[ \t]*\#(?:end)?region\b[^\n]*|'
    r'^[ \t]*\#pragma\s+warning\s+disable\b[^\n]*)|'
    r'(?P<literal>(?P<raw>"{3,})[\s\S]*?(?P=raw)|@"(?:[^"]|"")*"|'
    r'''"(?:[^"\\\n]|\\.)*"|(?<!\w)'(?:[^'\\\n]|\\.)*'|\x60(?:[^\x60\\]|\\[\s\S])*\x60)''',
    re.M,
)


def generated(path):
    return path.name.endswith((".g.cs", ".g.i.cs")) or ".generated." in path.name


def test_source(path):
    return "tests" in path.parts or path.name.startswith("test_") or bool(
        re.search(r"\.(?:test|spec)\.[^.]+$", path.name)
    )


def scan_paths(root):
    for folder, directories, files in os.walk(root):
        directories[:] = sorted(name for name in directories if name not in SKIP)
        for name in sorted(files):
            path = Path(folder, name)
            if path.suffix in SOURCE | {".csproj"} and not path.is_symlink():
                yield path.relative_to(root)


class Report:
    def __init__(self, repo, strict):
        self.repo = repo
        self.strict = strict
        self.files = 0
        self.errors = []
        self.debt = []
        self.warnings = []

    def add(self, path, line, rule, message, severity, *, symbol):
        getattr(self, {"error": "errors", "debt": "debt", "warn": "warnings"}[severity]).append(
            dict(path=path.as_posix(), line=line, rule=rule, message=message, symbol=symbol)
        )

    def result(self):
        failed = self.errors or (self.strict and (self.debt or self.warnings))
        return dict(status="FAIL" if failed else "PASS", repo=self.repo, files=self.files,
                    errors=self.errors, debt=self.debt, warnings=self.warnings)


def source_comments(path, text):
    if path.suffix == ".py":
        for token in tokenize.generate_tokens(io.StringIO(text).readline):
            if token.type == tokenize.COMMENT:
                yield token.start[0], token.end[0], token.start[1], token.string[1:]
        return
    line, cursor = 1, 0
    for match in TOKENS.finditer(text):
        line += text.count("\n", cursor, match.start())
        cursor = match.start()
        if match["comment"]:
            value = match[0].lstrip()
            leading = len(match[0]) - len(value)
            start = match.start() + leading
            yield line + match[0][:leading].count("\n"), line + match[0].count("\n"), \
                start - text.rfind("\n", 0, start) - 1, re.sub(r"^(?://|/\*|<!--|#)|(?:\*/|-->)$", "", value)


def frontend_mock_rules(text, report):
    tokens = list(TOKENS.finditer(text))
    code = list(text)
    for token in tokens:
        start, end = token.span()
        literal = token["literal"]
        if literal and re.fullmatch(r"""(['"])sinon(?:/[^'"]*)?\1""", literal):
            prefix = text[max(0, start - 200):start]
            if re.search(r"\b(?:require\s*\(|import\s*\(|from|import)\s*$", prefix):
                report(text.count("\n", 0, start) + 1, "TEST_NO_MOCK_FRAMEWORKS", "Sinon is forbidden in frontend tests", "error", symbol="<file>")
        code[start:end] = ["\n" if char == "\n" else " " for char in token[0]]
    for match in re.finditer(r"\b(?:vi|jest)\s*\.\s*mock\s*\(", "".join(code)):
        report(text.count("\n", 0, match.start()) + 1, "TEST_NO_MOCK_FRAMEWORKS", "Use real dependencies in frontend tests", "error", symbol="<file>")


def python_rules(tree, path, report, strict):
    controls = (ast.If, ast.For, ast.AsyncFor, ast.While, ast.Try, ast.TryStar, ast.Match)
    functions = (ast.FunctionDef, ast.AsyncFunctionDef, ast.Lambda)

    def visit(node, depth, elif_nodes, declarations):
        if isinstance(node, (ast.ClassDef, ast.FunctionDef, ast.AsyncFunctionDef)):
            declarations = (*declarations, node.name)
        symbol = ".".join(declarations) or "<module>"
        if isinstance(node, (ast.ClassDef, *functions)):
            depth = 0
        if isinstance(node, functions) and path.parts[0] == "tooling":
            for value in (*node.args.defaults, *node.args.kw_defaults):
                if value is not None:
                    report(value.lineno, "LLM_NO_DEFAULT_PARAMETERS", "Explicit function argument required", "debt", symbol=symbol)
        if isinstance(node, controls) and node not in elif_nodes:
            depth += 1
            if depth == 5:
                report(node.lineno, "LLM_MAX_NESTING_DEPTH", "Control flow exceeds four levels",
                       "error" if strict else "debt", symbol=symbol)
        if isinstance(node, ast.If) and node.orelse and isinstance(node.orelse[0], ast.If):
            nested = node.orelse[0]
            if nested.col_offset == node.col_offset:
                elif_nodes = {nested}
        if isinstance(node, ast.ExceptHandler) and (
            node.type is None or isinstance(node.type, ast.Name) and node.type.id == "Exception"
            and len(node.body) == 1 and isinstance(node.body[0], ast.Pass)
        ):
            report(node.lineno, "LLM_NO_SILENT_CATCH", "Use a specific exception and handle it", severity="error", symbol=symbol)
        if test_source(path) and isinstance(node, (ast.Import, ast.ImportFrom)):
            names = [item.name for item in node.names]
            if isinstance(node, ast.ImportFrom):
                names = [f"{node.module}.{name}" for name in names]
            if any(name in {"mock", "unittest.mock"} or name.startswith(("unittest.mock.", "mock.")) for name in names):
                report(node.lineno, "TEST_REAL_DEPENDENCY_PREFERRED", "Prefer a real dependency to mock", "debt", symbol="<file>")
        for child in ast.iter_child_nodes(node):
            visit(child, depth, elif_nodes, declarations)

    visit(tree, 0, set(), ())


def inspect_file(path, data, result, paired, single):
    result.files += 1
    try:
        text = data.decode("utf-8")
    except UnicodeDecodeError:
        result.add(path, 1, "TEXT_FORMAT", "Expected UTF-8", "error", symbol="<file>")
        return None
    if text.startswith("\ufeff") or "\r" in text or "\0" in text:
        result.add(path, 1, "TEXT_FORMAT", "Expected UTF-8 without BOM, LF and no NUL", "error", symbol="<file>")
        return None
    if text and not text.endswith("\n"):
        result.add(path, max(1, len(text.splitlines())), "TEXT_FORMAT", "Expected final LF", "error", symbol="<file>")
    if path.suffix == ".csproj":
        try:
            project = ET.fromstring(text)
        except ET.ParseError as error:
            result.add(path, error.position[0], "XML_SYNTAX", str(error), "error", symbol="<file>")
            return None
        packages = {node.get("Include", node.get("Update", "")) for node in project.iter()
                    if node.tag.split("}")[-1] in {"PackageReference", "GlobalPackageReference"}}
        for name in sorted(packages):
            if PACKAGE.fullmatch(name):
                line = next((index for index, value in enumerate(text.splitlines(), 1) if name in value), 1)
                result.add(path, line, "TEST_NO_MOCK_FRAMEWORKS", f"Mock package {name} is forbidden", "error", symbol="<file>")
        return None
    if path.suffix not in SOURCE or generated(path):
        return None

    lines = text.splitlines()
    tree = None
    if path.suffix == ".py":
        try:
            tree = ast.parse(text, filename=path.as_posix())
        except SyntaxError as error:
            result.add(path, error.lineno or 1, "PYTHON_SYNTAX", error.msg, "error", symbol="<file>")
            return None
    allowed = set()
    comment_only = set()
    comments = list(source_comments(path, text))
    for first, last, column, value in comments:
        if not lines[first - 1][:column].strip():
            comment_only.update(range(first, last + 1))
        for offset, raw in enumerate(value.splitlines()):
            body = raw.strip()
            line = first + offset
            match = ALLOW.fullmatch(body)
            if match:
                allowed.add((line, match[1]))
            elif body.startswith("lint-allow"):
                result.add(path, line, "LINT_UNJUSTIFIED_SUPPRESSION", "Expected lint-allow with a rule ID and reason", "error", symbol="<file>")
            if re.match(r"(?:end)?region\b", body) or DECORATION.fullmatch(body.lstrip("/ ")):
                result.add(path, line, "LLM_NO_NOISE_COMMENTS", "Remove region markers and decorative separators", "error", symbol="<file>")
    for first, _, _, value in comments:
        directive = DIRECTIVE.match(value.strip())
        if directive:
            rule = "LINT_UNJUSTIFIED_SUPPRESSION"
            suffix = value.strip()[directive.end():]
            if directive[0] == "noqa":
                suffix = re.sub(r"^\s*:\s*[A-Z]+\d+(?:\s*,\s*[A-Z]+\d+)*", "", suffix)
            reason = suffix.strip(" \t:-/#")
            if (first, rule) not in allowed and (first - 1, rule) not in allowed and (
                directive[0].startswith("pragma warning") or not reason
            ):
                result.add(path, first, rule, f"Justify {directive[0]}", "error", symbol="<file>")

    def report(line, rule, message, severity, *, symbol):
        if (line, rule) not in allowed and (line - 1, rule) not in allowed:
            result.add(path, line, rule, message, severity, symbol=symbol)

    tests = test_source(path)
    if not tests and len(lines) > 800:
        report(801, "LLM_MAX_FILE_LINES", f"{len(lines)} physical lines exceed 800", severity='error', symbol='<file>')
    if tree is not None:
        python_rules(tree, path, report, result.strict)
    if tests and path.suffix in FRONTEND:
        frontend_mock_rules(text, report)
    count = sum(bool(line.strip()) and index not in comment_only for index, line in enumerate(lines, 1))
    if count < 40:
        if tests:
            report(1, "TEST_NO_MICRO_TEST_FILES", f"{count} effective lines below 40", "debt", symbol='<file>')
        elif not single and path not in paired and path.suffix != ".vue" and (
            path.name not in {"Program.cs", "main.ts", "index.ts", "locale.ts"}
            and not path.as_posix().startswith(("sdk/", "adapter-runtime/", "plugins/specialized/"))
            and not re.search(r"""^\s*if\s+__name__\s*==\s*(['"])__main__\1\s*:""", text, re.M)
        ):
            report(1, "LLM_NO_FRAGMENTED_FILE", f"{count} effective lines below 40", "debt", symbol='<file>')
    return path.parent if not tests else None


def scan(root, repo, strict, *, blob, records, baseline, update_baseline):
    result = Report(repo, strict)
    if blob is not None:
        inspect_file(*blob, result, set(), True)
        return apply_baseline(result, baseline, update_baseline)
    paths = list(scan_paths(root) if records is None else (
        path for record in records if (path := Path(record["path"])).suffix in SOURCE | {".csproj"}
        and not SKIP.intersection(path.parts[:-1])
    ))
    partials = {}
    for path in paths:
        if path.suffix == ".cs":
            source = TOKENS.sub(" ", (root / path).read_text(encoding="utf-8", errors="replace"))
            namespace = re.search(r"\bnamespace\s+([\w.]+)\s*[;{]", source)
            owner = namespace[1] if namespace else path.parent
            for name in set(PARTIAL.findall(source)):
                partials.setdefault((owner, name), []).append(path)
    paired = {path for group in partials.values() if len(group) > 1 for path in group}
    folders = Counter()
    for path in sorted(paths):
        parent = inspect_file(path, (root / path).read_bytes(), result, paired, False)
        if parent is not None:
            folders[parent] += 1
    branches = {ancestor for folder in folders for ancestor in folder.parents}
    for folder, count in sorted(folders.items()):
        if count > 35 and folder not in branches:
            result.add(folder, 1, "LLM_FOLDER_FANOUT_HINT", f"{count} source files in a leaf directory", "warn",
                       symbol="<folder>")
    return apply_baseline(result, baseline, update_baseline)


def finding_key(item):
    return item["rule"], item["path"], item["symbol"]


def apply_baseline(result, baseline, update):
    stale = 0
    if baseline is not None or update is not None:
        file = baseline if baseline is not None else update
        document = {"format": "nexus.lint-baseline", "version": 1, "engines": {}}
        if baseline is not None or file.exists():
            document = json.loads(file.read_bytes())
            if document["format"] != "nexus.lint-baseline" or document["version"] != 1:
                raise ValueError(f"Unsupported lint baseline: {file}")
        counts = Counter(map(finding_key, result.debt))
        if update is not None:
            document["engines"]["python"] = [
                dict(rule=rule, path=path, symbol=symbol, count=counts[rule, path, symbol])
                for rule, path, symbol in sorted(counts)
            ]
            file.write_text(json.dumps(document, ensure_ascii=False, indent=2) + "\n",
                            encoding="utf-8", newline="\n")
        else:
            entries = document["engines"].get("python", [])
            limits = {finding_key(item): item["count"] for item in entries}
            stale = sum(counts[key] < limit for key, limit in limits.items())
            seen = Counter()
            remaining = []
            for item in result.debt:
                key = finding_key(item)
                seen[key] += 1
                limit = limits.get(key, 0)
                if seen[key] > limit:
                    message = f"{item['message']} (exceeds lint baseline: actual {counts[key]} > baseline {limit})"
                    result.errors.append(dict(item, message=message))
                else:
                    remaining.append(item)
            result.debt = remaining
    return dict(result.result(), staleBaselineCount=stale)


def emit(report, *, as_json, hard_only):
    if as_json:
        print(json.dumps(report, indent=2))
    else:
        for severity in ("errors", "debt", "warnings"):
            for item in report[severity] if not hard_only or severity == "errors" else ():
                print(f"{item['path']}:{item['line']}: {item['rule']} {item['message']}")
        print("lint: " + ", ".join(f"{len(report[key])} {key}" for key in ("errors", "debt", "warnings")))
        print(f"staleBaselineCount: {report['staleBaselineCount']}")
    return int(report["status"] == "FAIL")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=Path.cwd())
    parser.add_argument("--repo", choices=("host", "plugins"), required=True)
    parser.add_argument("--json", action="store_true")
    parser.add_argument("--strict-debt", action="store_true")
    parser.add_argument("--stdin-path", type=Path)
    baseline = parser.add_mutually_exclusive_group()
    baseline.add_argument("--baseline", type=Path)
    baseline.add_argument("--update-baseline", type=Path)
    args = parser.parse_args()
    path = args.stdin_path
    if path is not None and (path.anchor or ".." in path.parts or not path.name):
        parser.error("--stdin-path must be relative to the repository")
    if path is None and not args.root.is_dir():
        parser.error("--root must be an existing directory")
    blob = None if path is None else (path, sys.stdin.buffer.read())
    if path is not None and args.update_baseline is not None:
        parser.error("--update-baseline requires a repository scan")
    try:
        report = scan(args.root, args.repo, args.strict_debt, blob=blob,
                      baseline=args.baseline, update_baseline=args.update_baseline, records=None)
    except (OSError, ValueError, KeyError, TypeError) as error:
        parser.error(str(error))
    return emit(report, as_json=args.json, hard_only=False)


if __name__ == "__main__":
    raise SystemExit(main())
