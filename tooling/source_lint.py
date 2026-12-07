"""Check repository text and flag obvious performance regressions."""
import argparse
import ast
from pathlib import Path
import re
import subprocess
import sys

TEXT_SUFFIXES = set("""
.cs .ts .tsx .mts .cts .js .jsx .mjs .cjs .vue .css .scss .py .json .jsonc .yaml .yml .md
.sql .html .xml .csproj .props .targets .slnx .iss .isl .ps1 .cmd .bat .sh .toml .config .manifest .txt .svg
""".split())
TEXT_NAMES = {".editorconfig", ".gitattributes", ".gitignore", "LICENSE"}
CODE_ROOTS = {"apps", "src", "sdk", "plugins", "adapter-runtime"}
FRONTEND = {".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".mts", ".cts", ".vue"}
CS_RULES = {
    "PERF_NO_BUSY_POLLING": r"\bThread\.Sleep\s*\(",
    "PERF_NO_WRITETHROUGH_OR_FSYNC": r"\bFileOptions\.WriteThrough\b|\.Flush\(\s*(?:flushToDisk:\s*)?true\s*\)",
    "PERF_NO_SQLITE_UNSAFE_PRAGMA": r"\bPRAGMA\s+(?:synchronous\s*=\s*(?:OFF|0)|journal_mode\s*=\s*(?:OFF|MEMORY))\b",
}
FRONTEND_RULES = {"PERF_NO_FRONTEND_POLLING": r"\bsetInterval\s*\("}


def source_names(root):
    def listed(*args):
        result = subprocess.check_output(["git", "-C", str(root), "ls-files", "-z", *args])
        return set(result.decode("utf-8").split("\0")) - {""}

    return sorted(listed("--cached", "--others", "--exclude-standard") - listed("--deleted"))


def performance_findings(relative, text):
    path = Path(relative)
    if path.parts[0] not in CODE_ROOTS or path.name.endswith((".g.cs", ".generated.ts", ".generated.cjs")):
        return
    rules = CS_RULES if path.suffix == ".cs" else FRONTEND_RULES if path.suffix in FRONTEND else {}
    previous = ""
    for number, line in enumerate(text.splitlines(), 1):
        if not line.lstrip().startswith(("//", "/*", "*", "<!--")):
            source = line.split("//", 1)[0]
            for rule, pattern in rules.items():
                if re.search(pattern, source, re.IGNORECASE) and not re.search(
                        r"lint-allow:\s*" + rule + r"\s*-\s*\S+", previous + "\n" + line[len(source):]):
                    yield f"{relative}:{number}: {rule}"
        if line.strip():
            previous = line


def lint_blob(relative, raw):
    try:
        text = raw.decode("utf-8")
    except UnicodeDecodeError:
        return [f"{relative}: not UTF-8"]
    errors = []
    if text.startswith("\ufeff") or "\r" in text or "\0" in text:
        errors.append(f"{relative}: expected UTF-8 without BOM, LF, no NUL")
    if text and not text.endswith("\n"):
        errors.append(f"{relative}: missing final LF")
    if Path(relative).suffix == ".py":
        try:
            ast.parse(text, filename=relative)
        except SyntaxError as error:
            errors.append(f"{relative}:{error.lineno}: {error.msg}")
    errors.extend(performance_findings(relative, text))
    return errors


def check_text(root, names):
    errors = []
    for relative in names:
        path = root / relative
        if path.suffix.lower() not in TEXT_SUFFIXES and path.name not in TEXT_NAMES:
            continue
        errors.extend(lint_blob(relative, path.read_bytes()))
    for error in errors:
        print(error, flush=True)
    print(f"source check: {len(names)} files, {len(errors)} errors", flush=True)
    return int(bool(errors))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--stdin-path", required=True)
    relative = parser.parse_args().stdin_path
    findings = lint_blob(relative, sys.stdin.buffer.read())
    for finding in findings:
        print(finding)
    raise SystemExit(bool(findings))
