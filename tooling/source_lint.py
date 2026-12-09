"""Check repository text, performance rules and structural limits."""
import argparse
import ast
from collections import Counter
from io import BytesIO, StringIO
import json
from pathlib import Path
import re
import subprocess
import sys
import tokenize
import xml.etree.ElementTree as ET

TEXT_SUFFIXES = set("""
.cs .ts .tsx .mts .cts .js .jsx .mjs .cjs .vue .css .scss .py .json .jsonc .yaml .yml .md
.sql .html .xml .csproj .props .targets .slnx .iss .isl .ps1 .cmd .bat .sh .toml .config .manifest .txt .svg
""".split())
TEXT_NAMES = {".editorconfig", ".gitattributes", ".gitignore", "LICENSE"}
SOURCE_SUFFIXES = set(".cs .ts .tsx .vue .js .mjs .cjs .py .css .sql".split())
FRONTEND = set(".ts .tsx .js .jsx .mjs .cjs .mts .cts .vue".split())
CODE_ROOTS = {"apps", "src", "sdk", "plugins", "frontend", "adapter-runtime"}
POLICY = "tooling/lint-policy.json"
GENERATED = "tooling/generated_sources.json"
BANNED = re.compile(
    r"(?:.*(?:ReadLease|ValidationLease|EffectOutbox|DirectoryProtection|PhysicalDirectoryHandle|"
    r"PhysicalObjectMove|PhysicalObjectDeletion|ShadowStore|ProofLedger).*|ContractSchemas)\.cs|schemas\.generated\.ts",
    re.I,
)
PLATFORM = "src/platform/"
TREE_PATHS = tuple(PLATFORM + name + "/" for name in ("Configuration", "Execution", "Extensions"))
IDENTITY_PATHS = ("apps/web/",) + tuple(
    PLATFORM + name + "/" for name in ("Notifications", "Records", "Settings", "Scheduling", "Media")
)
SHA_PATHS = (
    "apps/web/", PLATFORM + "Records/", PLATFORM + "Configuration/ConfigFingerprint.cs",
    PLATFORM + "Settings/ConfigFingerprint.cs",
)
CATCH = "LLM_NO_SILENT_CATCH"
SHA = "PERF_SHA256_HOT_PATH_GUARD"
SLEEP = "PERF_NO_BUSY_POLLING"
FLUSH = "PERF_NO_WRITETHROUGH_OR_FSYNC"
POLL = "PERF_NO_FRONTEND_POLLING"
MUTEX = "PERF_NO_NAMED_MUTEX"
UNSAFE = "PERF_NO_SQLITE_UNSAFE_PRAGMA"
LOCK = "DEF_LINT_ALLOW_LOCK"
ARCHETYPES = "DEF_NO_BANNED_ARCHETYPES"
TREE = "DEF_NO_VERIFY_TREE_RESCAN"
BUDGET = "DEF_FILE_LINE_BUDGET"
SCHEMA = "DEF_NO_RUNTIME_JSON_SCHEMA"
ROUNDTRIP = "DEF_NO_ROUNDTRIP_DEEP_EQUALS"
TABLES = "DEF_SQLITE_TABLE_LOCK"
HOT = "DEF_NO_SQLITE_HOT_CHECK"
HANDLE = "DEF_NO_OS_HANDLE_SPREAD"
EXCEPTIONS = {CATCH, SHA, SLEEP, FLUSH, POLL, MUTEX, UNSAFE}
FENCED = {FLUSH, MUTEX, UNSAFE, POLL}

MESSAGES = {
    ARCHETYPES: ("禁止重新引入该防御性结构", "复用现有配置快照、事务和资源所有者"),
    TREE: ("写入路径禁止重新扫描资源树", "复用已捕获的配置快照和文件元数据"),
    BUDGET: ("手写文件最多 800 个物理行", "按现有业务职责拆分源码"),
    SCHEMA: ("禁止依赖或调用运行期 JSON Schema 校验", "使用有界解析及现有 DTO 的显式字段校验"),
    ROUNDTRIP: ("禁止序列化往返判等", "直接比较字段或对现有 JsonNode 使用 DeepEquals"),
    TABLES: ("禁止扩张 SQLite 表结构", "复用现有表、事务和资源引用"),
    HOT: ("只允许在数据库检查入口执行全库 PRAGMA 检查", "复用现有检查结果或查询所需的单条记录"),
    HANDLE: ("原生句柄或物理身份超出底层所有者边界", "使用现有路径、流或存储所有者 API"),
    CATCH: ("禁止静默吞掉未知异常", "捕获具体可恢复异常，或将错误交给现有失败处理"),
    SHA: ("变更检测热路径禁止使用 SHA-256", "采用现有 ConfigFingerprint 或 XxHash64"),
    SLEEP: ("禁止引入阻塞轮询", "等待现有完成信号，或采用可取消的异步等待"),
    FLUSH: ("强制落盘超出已授权的持久化边界", "使用普通缓冲写入或复用现有持久化事务"),
    POLL: ("禁止固定间隔前端轮询", "使用现有事件流或可取消的串行观察"),
    MUTEX: ("进程互斥超出安装器入口", "复用现有进程内门闩或安装器运行门闩"),
    UNSAFE: ("SQLite PRAGMA 超出已授权的连接边界", "复用 DatabaseConnections 的连接和事务设置"),
    LOCK: ("lint-allow 规则、路径、绑定或数量超出授权", "改用对应规则的轻量实现并删除无效标记"),
    "TEXT_FORMAT": ("源码文本格式无效", "使用无 BOM 的 UTF-8 和 LF 保存文件并移除 NUL"),
    "PYTHON_SYNTAX": ("Python 源码语法无效", "按仓库支持的 Python 语法修复对应语句"),
}
REQUIREMENT = (
    "  处理要求: 优先按上述替代方案改写。若确有必要例外或调整规则上限，"
    "必须立即停止并向用户说明触发条件、性能影响与必要性，取得明确授权后方可修改 tooling/lint-policy.json。"
)
DIRECTIVE = re.compile(r"lint-allow:[ \t]*(\w*)(?P<reason>[ \t]+-[ \t]+\S+)?")
SYMBOLS = {
    TREE: r"\bVerifyTree\s*\(", SCHEMA: r"\bJsonSchema\s*\.",
    SLEEP: r"\bThread\s*\.\s*Sleep\s*\(",
    FLUSH: r"\bFileOptions\s*\.\s*WriteThrough\b|\.\s*Flush\s*\(\s*(?:flushToDisk\s*:\s*)?true\s*\)|\bFlushFileBuffers\b",
    MUTEX: r"\bnew\s+(?:(?:global::)?System\.Threading\.)?Mutex\s*\(",
    SHA: r"\bSHA256\s*\.", POLL: r"\bsetInterval\s*\(",
}
SYMBOLS = {rule: re.compile(pattern) for rule, pattern in SYMBOLS.items()}
CS_CATCH = re.compile(
    r"\bcatch\s*(?:\(\s*(?:(?:global::)?System\.)?Exception(?:\s+\w+)?\s*\)\s*)?"
    r"(?:when\s*\(\s*true\s*\)\s*)?\{\s*\}"
)
JS_CATCH = re.compile(r"\bcatch\s*(?:\([^()]*\)\s*)?\{\s*\}")
CATCH_CANDIDATE = re.compile(r"catch\s*(?:\([^)]*\)\s*)?(?:when\s*\([^)]*\)\s*)?(?:/[/*]|\{\s*(?:\}|/[/*]))")
LEGACY_EVIDENCE = {
    SHA: SYMBOLS[SHA], POLL: re.compile(r"\bsetTimeout\s*\("),
    SLEEP: re.compile(r"\bTask\s*\.\s*Delay\s*\("),
    CATCH: re.compile(r"\bcatch\s*\{\s*return\s+null\s*;\s*\}"),
}
SERIALIZE = re.compile(r"\bJsonSerializer\s*\.\s*Serialize\s*\(")
ROUNDTRIP_PREFIX = re.compile(
    r"(?:\bEquals\s*\(|\bJson(?:Node|Document)\s*\.\s*Parse\s*\(|[!=]=\s*)(?:(?:global::)?System\.Text\.Json\.)?$"
)
PARENS = re.compile(r"[()]")
OS_SYMBOLS = re.compile(r"\b(?:GetFileInformationByHandle(?:Ex)?|BY_HANDLE_FILE_INFORMATION)\b")
FLUSH_BUFFER = re.compile(r"\bFlushFileBuffers\b")
SQL_TABLE = re.compile(r"\bCREATE\s+(?:TEMP(?:ORARY)?\s+|VIRTUAL\s+)?TABLE\b", re.I)
SQL_HOT = re.compile(r"\bPRAGMA\s+(?:\w+\s*\.\s*)?(?:quick_check|integrity_check|foreign_key_check)\b", re.I)
SQL_UNSAFE = re.compile(
    r"\bPRAGMA\s+(?:\w+\s*\.\s*)?(?:synchronous\s*[=(]\s*(?:OFF|0)|journal_mode\s*[=(]\s*(?:OFF|MEMORY))\b", re.I
)
SQL_SETTING = re.compile(r"\bPRAGMA\s+synchronous\s*=\s*(?:FULL|NORMAL)\b", re.I)

# Tokens retain offsets and line breaks so findings and comment bindings use the original source.
QUOTED = r""""(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])*'"""
LEX_C = re.compile(
    rf"(?P<skip>[^\"'`@<$\/]+)|(?P<comment>//[^\n]*|/\*[\s\S]*?\*/|<!--[\s\S]*?-->)|"
    rf'(?P<string>\$*(?P<raw>"{{3,}})[\s\S]*?(?P=raw)|(?:@\$|\$@|@)"(?:""|[^"])*"|{QUOTED}|`(?:\\.|[^`\\])*`)',
    re.S,
)
LEX_SQL = re.compile(r"""(?P<comment>--[^\n]*|/\*[\s\S]*?\*/)|'(?:''|[^'])*'|"(?:""|[^"])*" """.rstrip())
LEX_BLOCK = re.compile(rf"(?P<comment>/\*[\s\S]*?\*/|<!--[\s\S]*?-->)|{QUOTED}")
LEX_HASH = re.compile(rf"(?P<comment>#[^\n]*)|{QUOTED}")


def tokens(text, lexer):
    pieces, literals, comments = [], [], []
    end = 0
    for match in lexer.finditer(text):
        if lexer is LEX_C and match.lastgroup == "skip":
            continue
        token = match[0]
        comment = match["comment"]
        pieces.append(text[end:match.start()])
        spaces = re.sub(r"[^\n]", " ", token[1:]) if "\n" in token else " " * (len(token) - 1)
        pieces.append((" " if comment else "~") + spaces)
        if comment and "lint-allow:" in token and not token.startswith(("///", "/**")):
            comments.append((match.start(), match.end(), token))
        if not comment:
            literals.append((match.start(), token))
        end = match.end()
    pieces.append(text[end:])
    return "".join(pieces), literals, comments


def source_names(root):
    def listed(*args):
        result = subprocess.check_output(["git", "-C", str(root), "ls-files", "-z", *args])
        return set(result.decode("utf-8").split("\0")) - {""}

    return sorted(listed("--cached", "--others", "--exclude-standard") - listed("--deleted"))


def file_suffix(name):
    _, dot, ext = name.rpartition(".")
    return "." + ext.lower() if dot else ""


def in_paths(path, paths):
    return any(path.startswith(owner) if owner.endswith("/") else path == owner for owner in paths)


def diagnostic(path, line, rule, detail=""):
    reason, alternative = MESSAGES[rule]
    suffix = f" ({detail})" if detail else ""
    return f"{path}:{line}: [{rule}] {reason}{suffix}\n  替代方案: {alternative}\n{REQUIREMENT}"


def dependencies(name, text):
    if name == "package.json":
        manifest = json.loads(text)
        return {dependency.lower() for group in ("dependencies", "optionalDependencies", "peerDependencies")
                for dependency in manifest.get(group, {})} & {"ajv", "zod"}
    return {entry.get("Include", entry.get("Update", "")).lower()
            for entry in ET.fromstring(text).iter() if entry.tag.rsplit("}", 1)[-1] == "PackageReference"
            } & {"jsonschema.net", "njsonschema", "fluentvalidation"}


def roundtrips(code):
    for call in SERIALIZE.finditer(code):
        if ROUNDTRIP_PREFIX.search(code, 0, call.start()):
            yield call.start()
            continue
        depth = 1
        for paren in PARENS.finditer(code, call.end()):
            depth += 1 if paren[0] == "(" else -1
            if depth == 0:
                if code[paren.end():].lstrip().startswith(("==", "!=")):
                    yield call.start()
                break


def findings(path, suffix, code, literals, policy):
    if "catch" in code and (suffix == ".cs" or suffix in FRONTEND):
        catch = CS_CATCH if suffix == ".cs" else JS_CATCH
        yield from ((CATCH, m.start()) for m in catch.finditer(code))
    rules = [("JsonSchema", SCHEMA)]
    if suffix in FRONTEND:
        rules.append(("setInterval", POLL))
    if suffix == ".cs":
        if "JsonSerializer" in code:
            yield from ((ROUNDTRIP, offset) for offset in roundtrips(code))
        rules.extend((("Sleep", SLEEP), ("Mutex", MUTEX)))
        if "WriteThrough" in code or "Flush" in code:
            yield from ((FLUSH, m.start()) for m in SYMBOLS[FLUSH].finditer(code))
        for offset, fragment in literals:
            if "FlushFileBuffers" in fragment:
                yield from ((FLUSH, offset + m.start()) for m in FLUSH_BUFFER.finditer(fragment))
    if in_paths(path, SHA_PATHS):
        rules.append(("SHA256", SHA))
    for needle, rule in rules:
        if needle in code:
            yield from ((rule, m.start()) for m in SYMBOLS[rule].finditer(code))
    if path not in policy["osHandlePaths"]:
        for offset, fragment in [(0, code), *literals]:
            if "GetFileInformationByHandle" in fragment or "BY_HANDLE_FILE_INFORMATION" in fragment:
                yield from ((HANDLE, offset + m.start()) for m in OS_SYMBOLS.finditer(fragment))
    if "PhysicalObjectIdentity" in code and (policy["banPhysicalIdentity"] or path.startswith(IDENTITY_PATHS)):
        yield from ((HANDLE, m.start()) for m in re.finditer(r"\bPhysicalObjectIdentity\b", code))
    if suffix not in {".cs", ".sql"}:
        return
    sql = [(0, code)] if suffix == ".sql" else literals
    tables = [offset + m.start() for offset, fragment in sql if "create" in fragment.lower()
              for m in SQL_TABLE.finditer(fragment)]
    limit = policy["maxSqliteTables"] if path == policy["sqliteSchemaPath"] else 0
    yield from ((TABLES, offset) for offset in tables[limit:])
    for offset, fragment in sql:
        if "pragma" not in fragment.lower():
            continue
        if path not in policy["sqliteCheckPaths"]:
            yield from ((HOT, offset + m.start()) for m in SQL_HOT.finditer(fragment))
        yield from ((UNSAFE, offset + m.start()) for m in SQL_UNSAFE.finditer(fragment))


def directives(suffix, text):
    if suffix == ".py":
        lines = text.splitlines(keepends=True)
        return [(sum(map(len, lines[:start[0] - 1])) + start[1],
                 sum(map(len, lines[:end[0] - 1])) + end[1], token)
                for kind, token, start, end, _ in tokenize.generate_tokens(StringIO(text).readline)
                if kind == tokenize.COMMENT]
    if suffix in {".yaml", ".yml", ".sh", ".ps1", ".toml"}:
        return tokens(text, LEX_HASH)[2]
    if suffix in {".css", ".scss", ".html", ".xml", ".csproj", ".props", ".targets", ".svg"}:
        return tokens(text, LEX_BLOCK)[2]
    if suffix == ".jsonc":
        return tokens(text, LEX_C)[2]
    return []


def scan(path, raw, policy, generated, counts):
    directory, _, name = path.rpartition("/")
    suffix = file_suffix(name)
    if BANNED.fullmatch(name):
        yield diagnostic(path, 1, ARCHETYPES)
    try:
        text = raw.decode("utf-8")
    except UnicodeDecodeError:
        yield diagnostic(path, 1, "TEXT_FORMAT", "not UTF-8")
        return
    if text.startswith("\ufeff") or "\r" in text or "\0" in text:
        yield diagnostic(path, 1, "TEXT_FORMAT", "expected UTF-8 without BOM, LF, no NUL")
    if text and not text.endswith("\n"):
        yield diagnostic(path, text.count("\n") + 1, "TEXT_FORMAT", "missing final LF")
    if suffix == ".py":
        try:
            ast.parse(text, filename=path)
        except SyntaxError as error:
            yield diagnostic(path, error.lineno, "PYTHON_SYNTAX", error.msg)
            return
    generated = path in generated or name.lower().endswith(".g.cs")
    if suffix == ".cs" and path.startswith(TREE_PATHS) and "VerifyTree" in text:
        code = tokens(text, LEX_C)[0]
        for match in SYMBOLS[TREE].finditer(code):
            yield diagnostic(path, text.count("\n", 0, match.start()) + 1, TREE)
    if not generated and suffix in SOURCE_SUFFIXES and text.count("\n") + bool(text and not text.endswith("\n")) > 800:
        yield diagnostic(path, 801, BUDGET)
    production = not path.startswith(("tests/", "docs/")) and (
        suffix in {".cs", ".sql"} or directory.split("/", 1)[0] in CODE_ROOTS
    )
    if not path.startswith("tests/") and (suffix == ".csproj" or name == "package.json"):
        try:
            for dependency in sorted(dependencies(name, text)):
                yield diagnostic(path, 1, SCHEMA, dependency)
        except (ET.ParseError, ValueError) as error:
            yield diagnostic(path, 1, SCHEMA, str(error))
    comments, hits, evidence = [], [], []
    annotated = "lint-allow:" in text and path != "tooling/source_lint.py" and not path.startswith("tests/tooling/test_")
    if suffix in FRONTEND or suffix in {".cs", ".sql"}:
        candidate = ("JsonSerializer", "JsonSchema", "GetFileInformationByHandle",
                     "BY_HANDLE_FILE_INFORMATION", "PhysicalObjectIdentity", "Sleep", "Flush",
                     "WriteThrough", "Mutex", "setInterval")
        if annotated or production and (
            any(key in text for key in candidate) or suffix == ".sql"
            or "catch" in text and CATCH_CANDIDATE.search(text)
            or "SHA256" in text and in_paths(path, SHA_PATHS)
            or suffix == ".cs" and ("pragma" in text.lower() or SQL_TABLE.search(text))
        ):
            code, literals, comments = tokens(text, LEX_SQL if suffix == ".sql" else LEX_C)
            found = list(findings(path, suffix, code, literals, policy))
            hits = found if production else []
            if annotated and comments:
                evidence = [hit for hit in found if hit[0] in EXCEPTIONS - {POLL}]
                for rule, pattern in LEGACY_EVIDENCE.items():
                    evidence += [(rule, m.start()) for m in pattern.finditer(code)]
                evidence += [(UNSAFE, start + m.start()) for start, token in literals for m in SQL_SETTING.finditer(token)]
            if not annotated:
                comments = []
    elif annotated:
        comments = directives(suffix, text)
    bound = set()
    for start, end, comment in comments:
        markers = list(DIRECTIVE.finditer(comment))
        if not markers:
            continue
        marker = markers[0]
        rule, line = marker[1], text.count("\n", 0, start + marker.start()) + 1
        if len(markers) != 1 or rule not in EXCEPTIONS or not marker["reason"] or (
            rule in FENCED and not in_paths(path, policy["allowPaths"][rule])
        ) or (rule == SHA and in_paths(path, SHA_PATHS)):
            yield diagnostic(path, line, LOCK, rule)
            continue
        counts[rule] += 1
        nearby = [hit for hit in evidence if hit[0] == rule and hit not in bound and (
            text.count("\n", min(start, hit[1]), max(start, hit[1])) == 0
            or end <= hit[1] and not text[end:text.rfind("\n", end, hit[1]) + 1].strip()
        )]
        if nearby:
            bound.add(min(nearby, key=lambda hit: abs(hit[1] - start)))
        else:
            yield diagnostic(path, line, LOCK, rule)
    for rule, offset in sorted(hits, key=lambda hit: hit[1]):
        if (rule, offset) not in bound:
            yield diagnostic(path, text.count("\n", 0, offset) + 1, rule)


def lint_blob(relative, raw):
    root = Path(__file__).resolve().parents[1]
    policy = json.loads((root / POLICY).read_bytes())
    registry = root / GENERATED
    generated = generated_paths(registry.read_bytes() if registry.exists() else b"{}")
    return list(scan(relative.replace("\\", "/"), raw, policy, generated, Counter()))


def generated_paths(raw):
    return {entry["path"] for entry in json.loads(raw).get("files", [])}


def report(names, read):
    try:
        policy = json.loads(read(POLICY))
        generated = generated_paths(read(GENERATED) if GENERATED in names else b"{}")
        counts, errors = Counter(), []
        for path in names:
            name = path.rsplit("/", 1)[-1]
            if file_suffix(name) in TEXT_SUFFIXES or name in TEXT_NAMES:
                errors.extend(scan(path, read(path), policy, generated, counts))
        limits = {rule: policy["maxLintAllowsByRule"][rule] for rule in sorted(EXCEPTIONS)}
        limits["total"], counts["total"] = policy["maxLintAllows"], counts.total()
        for rule, limit in limits.items():
            count = counts[rule]
            if count > limit:
                errors.append(diagnostic(POLICY, 1, LOCK, f"{rule}: {count} > {limit}"))
    except (AttributeError, KeyError, OSError, ValueError, TypeError) as error:
        errors = [diagnostic(POLICY, 1, LOCK, str(error))]
    for error in errors:
        print(error, flush=True)
    print(f"source check: {len(names)} files, {len(errors)} errors", flush=True)
    return int(bool(errors))


def check_text(root, names):
    return report(names, lambda path: (root / path).read_bytes())


def index_snapshot(root):
    git = ["git", "-C", str(root)]
    listing = subprocess.check_output([*git, "ls-files", "--stage", "-z"])
    files = {}
    for entry in listing.split(b"\0")[:-1]:
        info, name = entry.split(b"\t", 1)
        mode, oid, stage = info.split()
        if stage != b"0":
            raise ValueError(f"Unmerged index path: {name.decode('utf-8')}")
        if mode != b"160000":
            files[name.decode("utf-8")] = oid
    objects = dict.fromkeys(files.values())
    request = b"".join(oid + b"\n" for oid in objects)
    batch = BytesIO(subprocess.check_output([*git, "cat-file", "--batch"], input=request))
    for oid in objects:
        header = batch.readline().split()
        if header[:2] != [oid, b"blob"] or len(header) != 3:
            raise ValueError(f"Expected index blob: {oid.decode('ascii')}")
        objects[oid] = batch.read(int(header[2]))
        if batch.read(1) != b"\n":
            raise ValueError(f"Truncated index blob: {oid.decode('ascii')}")
    return {path: objects[oid] for path, oid in files.items()}


def check_index(root):
    try:
        snapshot = index_snapshot(root)
    except (ValueError, subprocess.CalledProcessError) as error:
        print(diagnostic(POLICY, 1, LOCK, str(error)))
        return 1
    return report(sorted(snapshot), snapshot.__getitem__)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--stdin-path")
    mode.add_argument("--index", action="store_true")
    args = parser.parse_args()
    if args.index:
        raise SystemExit(check_index(Path.cwd()))
    errors = lint_blob(args.stdin_path, sys.stdin.buffer.read())
    for error in errors:
        print(error)
    raise SystemExit(bool(errors))
