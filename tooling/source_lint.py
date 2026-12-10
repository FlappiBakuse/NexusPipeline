"""Check repository text, performance rules and structural limits."""
import argparse
import ast
from collections import Counter, defaultdict
from io import BytesIO, StringIO
import json
from pathlib import Path
import posixpath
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
CODE_ROOTS = {"apps", "src", "sdk", "plugins", "frontend", "frontend-ui", "adapter-runtime"}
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
GC = "PERF_NO_GC_COLLECT"
STUB = "LLM_NO_UNFINISHED_STUB"
BROWSER_SECRET = "SEC_NO_BROWSER_SECRET_STORAGE"
SDK_ONLY = "ARCH_PLUGINS_SDK_ONLY"
SYNC = "PERF_NO_SYNC_OVER_ASYNC"
ZERO = "PERF_NO_NONSECRET_ZEROMEMORY"
EXCEPTIONS = {CATCH, SHA, SLEEP, FLUSH, POLL, MUTEX, UNSAFE}
FENCED = {FLUSH, MUTEX, UNSAFE, POLL}

VERIFY = "python -B tooling/source_lint.py"
NO_BYPASS = "禁止新增 lint-allow 或擅改 tooling/lint-policy.json"
GUIDES = {
    ARCHETYPES: ("文件名命中已禁用的防御性结构或生成物", NO_BYPASS + "，禁止改名保留同一结构或手改生成物",
                 "删除冗余结构，复用 ConfigurationDocument 或 DatabaseConnections", VERIFY),
    TREE: ("写入路径调用 VerifyTree 重新扫描资源树", NO_BYPASS,
           "复用事务开始时捕获的配置快照及文件元数据", VERIFY),
    BUDGET: ("手写文件超过 800 个物理行", NO_BYPASS + "，禁止压行或删空行凑 800 行",
             "沿现有业务职责拆分源码，保持入口和资源生命周期清晰", VERIFY),
    SCHEMA: ("命中运行期 JSON Schema 校验或依赖声明错误", NO_BYPASS + "，禁止手改生成物",
             "使用 BoundedJson、StrictJson 或 DTO 的显式字段校验", VERIFY),
    ROUNDTRIP: ("将 JsonSerializer.Serialize 用于往返判等", NO_BYPASS,
                "直接比较类型化字段，或对已有 JsonNode 使用 JsonNode.DeepEquals", VERIFY),
    TABLES: ("CREATE TABLE 超出已登记的 SQLite 表归属或额度", NO_BYPASS + "，禁止拆分 DDL 规避",
             "复用 NexusStateSchema.sql 中现有表及 DatabaseConnections 事务", VERIFY),
    HOT: ("在数据库检查入口以外运行全库 PRAGMA 检查", NO_BYPASS,
          "通过 DatabaseInspection 执行维护检查，业务路径查询所需记录", VERIFY),
    HANDLE: ("原生句柄 API 或物理身份逸出底层资源所有者", NO_BYPASS,
             "通过现有文件、流或 Storage/Files 的所有者接口访问资源", VERIFY),
    CATCH: ("空 catch 吞掉未限定的异常", NO_BYPASS,
            "捕获具体可恢复异常，或将错误交给现有失败处理（如控制面 ControlErrors）", VERIFY),
    SHA: ("变更检测热路径调用 SHA256", NO_BYPASS,
          "使用 ConfigFingerprint 或 XxHash64 进行非安全用途的变更检测", VERIFY),
    SLEEP: ("Thread.Sleep 阻塞线程等待", NO_BYPASS,
            "等待现有完成信号，或使用可取消的 Task.Delay", VERIFY),
    FLUSH: ("WriteThrough、Flush(true) 或 FlushFileBuffers 强制落盘", NO_BYPASS,
            "使用普通缓冲写入，或复用 DatabaseConnections 的现有持久化事务", VERIFY),
    POLL: ("setInterval 引入固定间隔前端轮询", NO_BYPASS,
           "订阅 ControlEventFeed 提供的事件流，按修订刷新对应视图", VERIFY),
    MUTEX: ("创建 Mutex 超出安装器的进程互斥边界", NO_BYPASS,
            "复用进程内同步原语，安装器复用 InstallerRuntimeGate", VERIFY),
    UNSAFE: ("PRAGMA 关闭同步保障或使用易失日志模式", NO_BYPASS,
             "复用 DatabaseConnections 配置的连接和事务", VERIFY),
    LOCK: ("lint-allow 规则、路径、事由、绑定或额度超出授权", NO_BYPASS + "，禁止转移标记占位",
           "按触发规则的替代方案改写，并移除对应无效标记", VERIFY),
    "TEXT_FORMAT": ("源码文本格式无效", NO_BYPASS + "，禁止通过扩展名绕过",
                    "使用无 BOM 的 UTF-8 和 LF 保存文件，移除 NUL 并补齐文件末尾 LF", VERIFY),
    "PYTHON_SYNTAX": ("Python 源码语法无效", NO_BYPASS,
                      "按仓库支持的 Python 语法修复报错语句及其上下文", VERIFY),
    GC: ("显式触发 GC 或阻塞等待终结器", NO_BYPASS + "，禁止包装调用以隐藏强制回收",
         "使用 using 或 await using 确定性释放资源，热路径复用 ArrayPool<byte>", VERIFY),
    STUB: ("生产路径主动抛出 NotImplementedException", NO_BYPASS + "，禁止用空实现或假成功代替",
           "完成领域用例，按现有结果契约返回明确的失败状态", VERIFY),
    BROWSER_SECRET: ("浏览器存储访问了明确的敏感字面键", NO_BYPASS + "，禁止改用别名或拼接键名隐藏",
                     "通过 Host 的 SecretFieldService 处理凭据，前端只接收 SecretStatus", VERIFY),
    SDK_ONLY: ("插件依赖了公开 SDK 及仓内共享模块以外的源码", NO_BYPASS + "，禁止改写路径或复制 Host 源码",
               "C# 使用 NexusPipeline.Extensibility，前端使用 @nexuspipeline/extension-sdk 或仓内 frontend-ui", VERIFY),
    SYNC: ("同步阻塞等待异步任务完成", NO_BYPASS + "，禁止改用 .Result 或包装同步等待",
           "沿调用链传递 async/await 与 CancellationToken，或向现有异步队列派发", VERIFY),
    ZERO: ("在已登记的安全或凭据清理边界以外调用 CryptographicOperations.ZeroMemory", NO_BYPASS,
           "普通缓冲区复用 ArrayPool<byte> 或正常回收，凭据交给 SecretFieldService 等秘密所有者", VERIFY),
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
    GC: r"\bGC\s*\.\s*(?:Collect|WaitForPendingFinalizers)\s*\(",
    STUB: r"\bthrow\s+new\s+(?:(?:global\s*::\s*)?System\s*\.\s*)?NotImplementedException\b",
    SYNC: r"\.\s*GetAwaiter\s*\(\s*\)\s*\.\s*GetResult\s*\(|\bTask\s*\.\s*Wait(?:All|Any)\s*\(",
    ZERO: r"\bCryptographicOperations\s*\.\s*ZeroMemory\s*\(",
    SDK_ONLY: r"\busing\s+(?:(?:static|\w+\s*=)\s*)?(?:global\s*::\s*)?NexusPipeline\s*\.\s*(?:Host|Platform|Core)\b",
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
TASK_TYPE = r"(?:(?:global\s*::\s*)?System\s*\.\s*Threading\s*\.\s*Tasks\s*\.\s*)?Task"
TASK_FACTORY = rf"\b{TASK_TYPE}\s*\.\s*(?:Run|Delay|WhenAll|WhenAny|FromResult|FromException|FromCanceled)"
TASK_VARIABLE = re.compile(rf"\b({TASK_TYPE}(?:\s*<[^;={{}}()]+>)?|var)\s+(\w+)\s*[=;,)]")
TASK_SOURCE = re.compile(rf"\s*(?:new\s+{TASK_TYPE}|{TASK_FACTORY}|{TASK_TYPE}\s*\.\s*CompletedTask)\b")
TASK_FACTORY_CALL = re.compile(rf"{TASK_FACTORY}\s*(?:<[^;={{}}()]+>)?\s*\(")
TASK_WAIT = re.compile(r"(?<![.\w])(?:this\s*\.\s*)?(\w+)\s*\.\s*Wait\s*\(")
WAIT_SUFFIX = re.compile(r"\s*\.\s*Wait\s*\(")
STORAGE_KEY = re.compile(
    r"(?<![.\w$])(?:(?:window|globalThis)\s*\.\s*)?(?:localStorage|sessionStorage)\s*"
    r"(?:(?:\.\s*(?P<method>getItem|setItem|removeItem)\s*\()|(?P<bracket>\[))\s*~"
    r"|(?<![.\w$])(?:(?:window|globalThis)\s*\.\s*)?document\s*\.\s*cookie\s*"
    r"(?:=(?!=)|\.\s*(?:includes|startsWith|indexOf|endsWith)\s*\()\s*(?P<cookie>~)"
)
SENSITIVE_KEY = re.compile(
    r"(?:token|secret|password|cookie|credentials?|authorization|bearer|"
    r"(?:access|refresh|auth|session|id)[_-]?token|(?:api|private)[_-]?key)", re.I,
)
MODULE_LITERAL = re.compile(r"(?<![.\w$])(?:from\s*|import\s*(?:\(\s*)?|require\s*\(\s*)~")
HOST_ROOTS = ("apps/host/", "apps/web/", "apps/desktop/", "src/core/", "src/platform/")
PUBLIC_SDK_PROJECT = "../nexuspipeline/sdk/dotnet/nexuspipeline.extensibility.csproj"

# Tokens retain offsets and line breaks so findings and comment bindings use the original source.
QUOTED = r""""(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])*'"""
LEX_C = re.compile(
    rf"(?P<skip>[^\"'`@<$\/]+)|(?P<comment>//[^\n]*|/\*[\s\S]*?\*/|<!--[\s\S]*?-->)|"
    rf'(?P<string>\$*(?P<raw>"{{3,}})[\s\S]*?(?P=raw)|(?P<interpolated>@\$"|\$@"|\$")|@"(?:""|[^"])*"|{QUOTED}|`(?:\\.|[^`\\])*`)',
    re.S,
)
LEX_SQL = re.compile(r"""(?P<comment>--[^\n]*|/\*[\s\S]*?\*/)|'(?:''|[^'])*'|"(?:""|[^"])*" """.rstrip())
LEX_BLOCK = re.compile(rf"(?P<comment>/\*[\s\S]*?\*/|<!--[\s\S]*?-->)|{QUOTED}")
LEX_HASH = re.compile(rf"(?P<comment>#[^\n]*)|{QUOTED}")


def interpolation_end(text, opener):
    verbatim = "@" in opener["interpolated"]
    offset, depth = opener.end(), 0
    while offset < len(text):
        char = text[offset]
        if depth:
            if char in "\"'@$/":
                token = LEX_C.match(text, offset)
                if token and token.lastgroup in {"comment", "string"}:
                    offset = interpolation_end(text, token) if token["interpolated"] else token.end()
                    continue
            if char == "{":
                depth += 1
            elif char == "}":
                depth -= 1
        elif (not verbatim and char == "\\") or text.startswith(("{{", "}}"), offset):
            offset += 2
            continue
        elif char == '"':
            if not verbatim or not text.startswith('""', offset):
                return offset + 1
            offset += 2
            continue
        elif char == "{":
            depth = 1
        offset += 1
    return min(offset, len(text))


def tokens(text, lexer, *, csharp=False):
    pieces, literals, comments = [], [], []
    end = cursor = 0
    while match := lexer.search(text, cursor):
        cursor = match.end()
        if lexer is LEX_C and match.lastgroup == "skip":
            continue
        if csharp and match["interpolated"]:
            cursor = interpolation_end(text, match)
        token = text[match.start():cursor]
        comment = match["comment"]
        pieces.append(text[end:match.start()])
        spaces = re.sub(r"[^\n]", " ", token[1:]) if "\n" in token else " " * (len(token) - 1)
        pieces.append((" " if comment else "~") + spaces)
        if comment and "lint-allow:" in token and not token.startswith(("///", "/**")):
            comments.append((match.start(), cursor, token))
        if not comment:
            literals.append((match.start(), token))
        end = cursor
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
    reason, bypass, alternative, command = GUIDES[rule]
    suffix = f" ({detail})" if detail else ""
    guidance = (
        f"{path}:{line}: [{rule}] 原因: {reason}{suffix}\n"
        f"  禁止绕过: {bypass}\n  替代方案: {alternative}\n  复验命令: {command}"
    )
    if rule in EXCEPTIONS | {LOCK, SYNC, ZERO}:
        guidance += "\n" + REQUIREMENT
    return guidance


def dependencies(name, text, project):
    if name == "package.json":
        manifest = json.loads(text)
        return {dependency.lower() for group in ("dependencies", "optionalDependencies", "peerDependencies")
                for dependency in manifest.get(group, {})} & {"ajv", "zod"}
    return {entry.get("Include", entry.get("Update", "")).lower()
            for entry in project.iter() if entry.tag.rsplit("}", 1)[-1] == "PackageReference"
            } & {"jsonschema.net", "njsonschema", "fluentvalidation"}


def host_reference(path, reference, *, project=False):
    reference = reference.replace("\\", "/")
    if project:
        reference = re.sub(r"^\$\((?:MSBuildThisFileDirectory|MSBuildProjectDirectory)\)[/]*", "", reference, flags=re.I)
    candidate = posixpath.normpath(posixpath.join(posixpath.dirname(path), reference)).lower()
    if project and candidate == PUBLIC_SDK_PROJECT:
        return False
    return candidate.startswith(("../", "/", *HOST_ROOTS)) or candidate == ".." or (
        project and bool(re.match(r"^[a-z]:", reference, re.I))
    )


def task_waits(code):
    tasks = {
        match[2] for match in TASK_VARIABLE.finditer(code)
        if match[1] != "var" or TASK_SOURCE.match(code, match.end())
    }
    for call in TASK_WAIT.finditer(code):
        if call[1] in tasks:
            yield call.start()
    for call in TASK_FACTORY_CALL.finditer(code):
        end = call_end(code, call.end())
        if end is not None and WAIT_SUFFIX.match(code, end):
            yield call.start()


def frontend_findings(path, code, literals, policy):
    by_offset = dict(literals)
    for match in STORAGE_KEY.finditer(code):
        offset = match.end() - 1
        literal = by_offset.get(offset)
        if literal is None:
            continue
        key = literal[1:-1]
        if match["cookie"]:
            key, separator, _ = key.partition("=")
            if not separator:
                continue
            key = key.strip()
        else:
            delimiter = "]" if match["bracket"] else "," if match["method"] == "setItem" else ")"
            # A call with a trailing comma still passes the same literal key.
            valid = (delimiter, ",") if delimiter == ")" else (delimiter,)
            if not code[offset + len(literal):].lstrip().startswith(valid):
                continue
        if SENSITIVE_KEY.fullmatch(key):
            yield BROWSER_SECRET, offset
    if policy.get("enforcePluginsSdkOnly"):
        for match in MODULE_LITERAL.finditer(code):
            offset = match.end() - 1
            reference = by_offset.get(offset, "")[1:-1]
            if reference.startswith(("./", "../")) and host_reference(path, reference):
                yield SDK_ONLY, offset


def call_end(code, offset):
    depth = 1
    for paren in PARENS.finditer(code, offset):
        depth += 1 if paren[0] == "(" else -1
        if depth == 0:
            return paren.end()
    return None


def roundtrips(code):
    for call in SERIALIZE.finditer(code):
        if ROUNDTRIP_PREFIX.search(code, 0, call.start()):
            yield call.start()
            continue
        end = call_end(code, call.end())
        if end is not None and code[end:].lstrip().startswith(("==", "!=")):
            yield call.start()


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
        rules.extend((("GC", GC), ("NotImplementedException", STUB)))
        allow_paths = policy["allowPaths"]
        if not in_paths(path, allow_paths.get(SYNC, ())):
            if "Wait" in code or "GetAwaiter" in code:
                yield from ((SYNC, m.start()) for m in SYMBOLS[SYNC].finditer(code))
            if "Wait" in code:
                yield from ((SYNC, offset) for offset in task_waits(code))
        if not {"Security", "Secrets"}.intersection(path.split("/")[:-1]) and not in_paths(path, allow_paths.get(ZERO, ())):
            rules.append(("ZeroMemory", ZERO))
        if policy.get("enforcePluginsSdkOnly"):
            rules.append(("NexusPipeline", SDK_ONLY))
        if "WriteThrough" in code or "Flush" in code:
            yield from ((FLUSH, m.start()) for m in SYMBOLS[FLUSH].finditer(code))
        for offset, fragment in literals:
            if "FlushFileBuffers" in fragment:
                yield from ((FLUSH, offset + m.start()) for m in FLUSH_BUFFER.finditer(fragment))
    if suffix in FRONTEND:
        yield from frontend_findings(path, code, literals, policy)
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


def scan(path, raw, policy, generated, counts, occupied=None):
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
        code = tokens(text, LEX_C, csharp=True)[0]
        for match in SYMBOLS[TREE].finditer(code):
            yield diagnostic(path, text.count("\n", 0, match.start()) + 1, TREE)
    lines = text.count("\n") + bool(text and not text.endswith("\n"))
    if not generated and suffix in SOURCE_SUFFIXES and lines > 800:
        yield diagnostic(path, 801, BUDGET, f"{lines} > 800")
    production = not path.startswith(("tests/", "docs/")) and (
        suffix in {".cs", ".sql"} or directory.split("/", 1)[0] in CODE_ROOTS
    )
    if not path.startswith("tests/") and (suffix == ".csproj" or name == "package.json"):
        try:
            project = ET.fromstring(text) if suffix == ".csproj" else None
            for dependency in sorted(dependencies(name, text, project)):
                yield diagnostic(path, 1, SCHEMA, dependency)
            if project is not None and policy.get("enforcePluginsSdkOnly"):
                for entry in project.iter():
                    if entry.tag.rsplit("}", 1)[-1] == "ProjectReference":
                        for reference in entry.get("Include", "").split(";"):
                            if host_reference(path, reference.strip(), project=True):
                                yield diagnostic(path, 1, SDK_ONLY, f"ProjectReference {reference.strip()}")
        except (ET.ParseError, ValueError) as error:
            yield diagnostic(path, 1, SCHEMA, str(error))
    comments, hits, evidence = [], [], []
    annotated = "lint-allow:" in text and path != "tooling/source_lint.py" and not path.startswith("tests/tooling/test_")
    if suffix in FRONTEND or suffix in {".cs", ".sql"}:
        candidate = ("JsonSerializer", "JsonSchema", "GetFileInformationByHandle",
                     "BY_HANDLE_FILE_INFORMATION", "PhysicalObjectIdentity", "Sleep", "Flush",
                     "WriteThrough", "Mutex", "setInterval", "GC", "NotImplementedException", "GetAwaiter",
                     "Wait", "ZeroMemory", "localStorage", "sessionStorage", "cookie")
        if annotated or production and (
            any(key in text for key in candidate) or suffix == ".sql"
            or "catch" in text and CATCH_CANDIDATE.search(text)
            or "SHA256" in text and in_paths(path, SHA_PATHS)
            or suffix == ".cs" and ("pragma" in text.lower() or SQL_TABLE.search(text))
            or policy.get("enforcePluginsSdkOnly") and ("NexusPipeline" in text or suffix in FRONTEND)
        ):
            code, literals, comments = tokens(text, LEX_SQL if suffix == ".sql" else LEX_C, csharp=suffix == ".cs")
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
        if occupied is not None:
            occupied[rule].append(f"{path}:{line}")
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
        counts, occupied, errors = Counter(), defaultdict(list), []
        for path in names:
            name = path.rsplit("/", 1)[-1]
            if file_suffix(name) in TEXT_SUFFIXES or name in TEXT_NAMES:
                errors.extend(scan(path, read(path), policy, generated, counts, occupied))
        limits = {rule: policy["maxLintAllowsByRule"][rule] for rule in sorted(EXCEPTIONS)}
        limits["total"], counts["total"] = policy["maxLintAllows"], counts.total()
        for rule, limit in limits.items():
            count = counts[rule]
            if count > limit:
                sites = sorted(site for values in occupied.values() for site in values) if rule == "total" else occupied[rule]
                listing = "\n".join(f"    {site}" for site in sites)
                errors.append(diagnostic(POLICY, 1, LOCK, f"{rule}: {count} > {limit}") + f"\n  已占用:\n{listing}")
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
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--stdin-path")
    mode.add_argument("--index", action="store_true")
    mode.add_argument("path", nargs="?")
    args = parser.parse_args()
    if args.index:
        raise SystemExit(check_index(Path.cwd()))
    if args.stdin_path is not None:
        errors = lint_blob(args.stdin_path, sys.stdin.buffer.read())
    else:
        root = Path(__file__).resolve().parents[1]
        if args.path is None:
            raise SystemExit(check_text(root, source_names(root)))
        path = Path(args.path).resolve()
        errors = lint_blob(path.relative_to(root).as_posix(), path.read_bytes())
    for error in errors:
        print(error)
    raise SystemExit(bool(errors))
