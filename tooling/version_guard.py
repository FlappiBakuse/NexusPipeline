"""Check owned version declarations and detect new version markers offline."""
import argparse
from collections import Counter, defaultdict
import json
from pathlib import Path, PurePosixPath
import re
import subprocess
import sys


POLICY = "tooling/version-policy.json"
ENGINE = "tooling/version_guard.py"
WORKFLOW = ".github/workflows/ci.yml"
PROTECTED = (POLICY, ENGINE, WORKFLOW)
SOURCE_SUFFIXES = frozenset((".cs", ".py", ".ts", ".tsx", ".js", ".mjs", ".cjs", ".vue",
                            ".json", ".csproj", ".props", ".manifest", ".iss", ".sql"))
EXTENSION_PATH = re.compile(r"plugins/(?:managed|specialized)/[^/]+/extension\.json")
INSTRUCTION = ("暂停本次版本变更。严禁静默升级或在开发期频繁升版；请立即向用户说明拟升级的版本位点、"
               "变更原因及影响范围，获得明确授权后再决定后续操作。")
FORMAT_FIELD = (r"(?:[a-z]*(?:format|schema|storage|snapshot|protocol|receipt|registry|manifest|contract|abi"
                r"|config|index|backup|checkpoint|journal|draft|payload|envelope|exchange|state)Version"
                r"|readerProtocol|uiAbi|user_version|format_version)")
PRODUCT_FIELD = r"(?:packageVersion|minHostVersion|hostVersion|productVersion|sdkVersion)"
FIELD_END = r"""(?:["'](?:\]|\))?)?"""
OPERATOR = r"\s*(?:!==|===|!=|==|=|:|\bis(?:\s+not)?\b|,)\s*"
NUMBER = r"-?\d+(?:\.\d+)*(?:-[a-zA-Z0-9.-]+)?"
DOMAIN = (r"(?:nexus[./_-][a-zA-Z0-9._/-]*?|windows-user-dpapi-utf8|payload-manifest|no-store-change"
          r"|single-delta|transaction-recovery|/?control|win-x64-en-zh)"
          r"(?:[-._/]v(?P<ordinal>\d+)(?!\d|\.\d)|/(?P<entropy>\d+)(?=[:/\\\"']))"
          r"(?:/[0-9]+(?=[:/\\\"']))?(?:[-!][a-zA-Z0-9-]*)?")
DOMAIN_PATTERN = re.compile(r"""(?<=["'\x60])""" + DOMAIN, re.IGNORECASE)
FIELD_PATTERN = re.compile(
    r"\b(?P<field>" + FORMAT_FIELD + "|" + PRODUCT_FIELD + r"|version)" + FIELD_END
    + OPERATOR + r"""["']?(?P<value>""" + NUMBER + r""")(?![\w.])""", re.IGNORECASE)
SCHEMA_PROPERTY = re.compile(r'"(?P<field>' + FORMAT_FIELD + r'|version|installationGeneration)"\s*:\s*(?=\{)',
                             re.IGNORECASE)
GENERATION_PATTERN = re.compile(
    r"""\b(?P<field>installationGeneration|generation)""" + FIELD_END + OPERATOR
    + r"""["']v(?P<value>\d+)["']""", re.IGNORECASE)
XML_PATTERN = re.compile(r"<(?P<field>Version|AssemblyVersion|FileVersion)>\s*(?P<value>" + NUMBER + r")\s*</",
                         re.IGNORECASE)
WINDOWS_IDENTITY = re.compile(r'<assemblyIdentity\b(?=[^<>]*\bname="NexusPipeline\.)'
                              r'[^<>]*?\bversion="(?P<value>[^"]+)"')
POSITIONAL_PATTERN = re.compile(
    r"""["'](?P<field>(?:nexus|maa)[.-][a-zA-Z0-9.-]+)["']\s*,\s*(?P<value>-?\d+)(?=\s*[,)]|\s*})""")
JSON_DECODER = json.JSONDecoder()
JSON_DELIMITER = re.compile(r"\s*[:{,]\s*")
QUOTED_FORMAT = re.compile(r"""["'](?:format|kind)["']\s*:\s*["']nexus[.-]|["']nexus[.-]""")
EXTERNAL_FIELDS = {
    # External protocol dates, request values, and existing runtime projections.
    "apps/host/Control/Mcp/McpControl.cs":
        r'private const string Version = "\d{4}-\d{2}-\d{2}";|\bprotocolVersion = Version\b',
    "plugins/managed/game-activities/src/Domain/SraFeed.cs": r'Text\(root,\s*"version",\s*\d+\)',
    "plugins/managed/game-checkin/src/Application/TajiduoAuthentication.cs":
        r'\["sdkVersion"\]\s*=\s*"\d+(?:\.\d+)+"|\[seconds \? "versionCode" : "version"\]\s*=\s*"\d+"',
    "plugins/managed/maa-framework/frontend/src/editor.ts": r'\bconst version = this\.draft\.version[;,]',
    "plugins/managed/maa-framework/frontend/src/maa-import.ts": r'\bconst version = this\.version\(\)[;,]',
    "plugins/managed/maa-framework/frontend/src/ordinary-profile.ts": r'\bschemaVersion: profile\.schemaVersion,',
}


CODE_SUFFIXES = frozenset((".cs", ".py", ".ts", ".tsx", ".js", ".mjs", ".cjs", ".vue"))
QUOTED = r"""(?:"(?:\\.|[^"\\\r\n])*"|'(?:\\.|[^'\\\r\n])*')"""
MULTILINE = r"""(?:"{3,}[\s\S]*?"{3,}|'{3}[\s\S]*?'{3})"""
C_STYLE = re.compile(
    MULTILINE + r"""|@"(?:""|[^"])*"|`(?:\\.|[^`\\])*`|""" + QUOTED
    + r"|(?P<comment>//[^\n]*|/\*[\s\S]*?\*/)")
PY_STYLE = re.compile(MULTILINE + "|" + QUOTED + r"|(?P<comment>#[^\n]*)")
VUE_STYLE = re.compile(C_STYLE.pattern.replace("(?P<comment>", r"(?P<comment><!--[\s\S]*?-->|"))
RHS_END = re.compile(r"[ \t]*(?:as\s+const\b[ \t]*)?(?:[;,)}\]]|$|\n(?!\s*[+*/%&|^?.-]))")
TEST_END = re.compile(r"[ \t]*(?:[|&?:]|(?:and|or|else|in|if)\b)")
DYNAMIC_FIELD = re.compile(
    r"\b(?P<field>" + FORMAT_FIELD + "|" + PRODUCT_FIELD + r"""|installationGeneration|version)"""
    + r"""(?:"\]|'\]|["'])?\s*(?P<operator>=(?!=|>)|:)\s*(?P<value>[^\n;,})]+)""", re.IGNORECASE)
DOMAIN_JOIN = re.compile(
    r"""["'\x60](?P<prefix>(?:nexus[./_-]|/?control/v)[a-zA-Z0-9._/-]*)"""
    r"""(?:\$\{|["'\x60][ \t]*\\?\s*(?:\+[ \t]*\s*|(?=["'])))""", re.IGNORECASE)
JOINED_STRINGS = re.compile(r"""["'][a-zA-Z0-9._/-]+["'](?:\s*(?:\+\s*|\\\s*)?["'][a-zA-Z0-9._/-]+["'])*""")


def code_source(path, source):
    suffix = PurePosixPath(path).suffix
    patterns = {".py": PY_STYLE, ".vue": VUE_STYLE}
    if suffix not in CODE_SUFFIXES:
        return source
    return patterns.get(suffix, C_STYLE).sub(
        lambda match: re.sub(r"[^\n]", " ", match[0]) if match["comment"] is not None else match[0], source)


def literal_end(source, offset, comparison=False):
    return RHS_END.match(source, offset) or (comparison and TEST_END.match(source, offset))


def selector_match(path, source, selector, match):
    if PurePosixPath(path).suffix not in CODE_SUFFIXES:
        return True
    prefix = source[match.start():match.start("value")]
    rhs = selector.get("rhs")
    suffix = source[match.end("value"):match.end()]
    if rhs is None and suffix in ("", '"', "'") and re.search(r"""[=:]\s*["']?$""", prefix):
        rhs = "comparison" if re.search(r"""(?:!=|==)\s*["']?$""", prefix) else "literal"
    if rhs:
        end = match.end("value")
        if source[end:end + 1] in ('"', "'"):
            end += 1
        if not literal_end(source, end, rhs == "comparison"):
            return False
    return True


def selector_matches(path, source, selector):
    matches = [match for match in re.finditer(selector["pattern"], source, re.MULTILINE)
               if selector_match(path, source, selector, match)]
    if "contexts" not in selector:
        return [matches]
    return [[match for match in matches if re.sub(r"\s+", " ", source[:match.start()]).endswith(before)
             and re.sub(r"\s+", " ", source[match.end():]).startswith(after)]
            for before, after in selector["contexts"]]


class GitView:
    def __init__(self, root, revision=None):
        self.root = root
        self.revision = revision

    def git(self, *args, optional=False):
        result = subprocess.run(["git", "-C", str(self.root), *args], stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        if result.returncode and not optional:
            raise ValueError(result.stderr.decode("utf-8", errors="replace").strip())
        return result.stdout if result.returncode == 0 else None

    def paths(self):
        if self.revision == ":":
            raw = self.git("ls-files", "--cached", "-z")
        elif self.revision:
            raw = self.git("ls-tree", "-rz", "--name-only", self.revision)
        else:
            raw = self.git("ls-files", "--cached", "--others", "--exclude-standard", "-z")
        paths = set(raw.decode("utf-8").split("\0")) - {""}
        if self.revision is None:
            paths = {path for path in paths if (self.root / path).is_file()}
        return paths

    def read(self, path):
        if self.revision is None:
            source = self.root / path
            return source.read_bytes() if source.is_file() else None
        object_name = ":" + path if self.revision == ":" else self.revision + ":" + path
        return self.git("show", object_name, optional=True)

    def changes(self, base, paths):
        if base is None:
            return paths
        args = ("--cached",) if self.revision == ":" else ()
        end = (self.revision,) if self.revision not in (None, ":") else ()
        raw = self.git("diff", "--name-only", "--no-renames", "-z", *args, base, *end)
        changed = set(raw.decode("utf-8").split("\0")) - {""}
        if self.revision is None:
            raw = self.git("ls-files", "--others", "--exclude-standard", "-z")
            changed.update(raw.decode("utf-8").split("\0"))
        return changed & paths


def json_at(source, keys, position=0):
    """Return the value and position at an object path while skipping sibling values."""
    position = re.compile(r"\s*").match(source, position).end()
    for key in keys:
        if position >= len(source) or source[position] != "{":
            return None
        position = JSON_DELIMITER.match(source, position).end()
        found = None
        while source[position] != "}":
            member, end = JSON_DECODER.raw_decode(source, position)
            position = JSON_DELIMITER.match(source, end).end()
            _, end = JSON_DECODER.raw_decode(source, position)
            if member == key:
                if found is not None:
                    raise ValueError("Duplicate JSON version path: " + "/".join(keys))
                found = position
            separator = JSON_DELIMITER.match(source, end)
            if not separator:
                break
            position = separator.end()
        if found is None:
            return None
        position = found
    return JSON_DECODER.raw_decode(source, position)[0], position


def diagnostic(policy, code, path, line=1, *, entry=None, old=None, new=None, affected=None):
    entry = entry or {}
    return dict(code=code, repository=policy["repository"], cycle=entry.get("cycle", policy["cycle"]),
                id=entry.get("id", code.lower()), path=path, line=line, old=old, new=new,
                affected=entry.get("affected", affected or [path]), requiredAction="STOP_AND_ASK_USER",
                instruction=INSTRUCTION)


def declaration_errors(policy, read):
    errors = []
    covered = set()
    sources = {}
    for entry in policy["declarations"]:
        observed = defaultdict(set)
        changes = []
        for selector in entry["selectors"]:
            path = selector["path"]
            if path not in sources:
                data = read(path)
                sources[path] = code_source(path, data.decode("utf-8")) if data is not None else ""
            source = sources[path]
            lines = selector["lines"]
            expected = selector.get("value", entry["value"])
            if "json" in selector:
                located = json_at(source, selector["json"]) if source else None
                groups = [[(str(located[0]), located[1])] if located else []]
            else:
                groups = [[(match["value"], match.start("value")) for match in matches]
                          for matches in selector_matches(path, source, selector)]
            sizes = [1] * len(lines) if "contexts" in selector else [len(lines)]
            for index, (matches, count) in enumerate(zip(groups, sizes, strict=True)):
                if len(matches) < count:
                    errors.append(diagnostic(policy, "VERSION_DECLARATION_MISSING", path, lines[index + len(matches)],
                                             entry=entry, old=expected))
                if len(matches) > count:
                    line = source.count("\n", 0, matches[count][1]) + 1
                    errors.append(diagnostic(policy, "VERSION_OWNER_UNKNOWN", path, line, entry=entry,
                                             old=count, new=len(matches)))
            for value, offset in (match for group in groups for match in group):
                line = source.count("\n", 0, offset) + 1
                covered.add((path, line, value))
                observed[str(expected)].add(value)
                if value != str(expected):
                    changes.append((path, line, expected, value))
        projection_mismatch = (any(len(values) > 1 for values in observed.values())
                               or any(expected in values for expected, values in observed.items()))
        for path, line, expected, value in changes:
            errors.append(diagnostic(policy, "VERSION_CHANGE_REQUIRES_APPROVAL", path, line,
                                     entry=entry, old=expected, new=value))
            if projection_mismatch:
                errors.append(diagnostic(policy, "VERSION_PROJECTION_MISMATCH", path, line,
                                         entry=entry, old=expected, new=value))
    return errors, covered


def markers(path, source):
    name = PurePosixPath(path).name
    if name in ("package-lock.json", "package.json"):
        field = "packageversion" if path.startswith("plugins/") else "sdkversion" if path.startswith("sdk/") else "hostversion"
        locations = [("version",)] if name == "package.json" else [("version",), ("packages", "", "version")]
        for location in locations:
            found = json_at(source, location)
            if found:
                value, offset = found
                yield offset, field, str(value), str(value)
        # Dependency versions in npm locks are external. Their two root projections are owned.
        if name == "package-lock.json":
            return
    external = list(re.finditer(EXTERNAL_FIELDS[path], source)) if path in EXTERNAL_FIELDS else ()
    for pattern in (FIELD_PATTERN, GENERATION_PATTERN, XML_PATTERN):
        for match in pattern.finditer(source):
            field, value = match["field"].lower(), match["value"]
            if any(item.start() <= match.start() < item.end() for item in external):
                continue
            if name.endswith(".manifest") and field in ("manifestversion", "version"):
                continue
            if pattern == XML_PATTERN and field == "version":
                field = "sdkversion" if path.startswith("sdk/") else "packageversion" if path.startswith("plugins/") else "hostversion"
            yield match.start("value"), field, value, value
    if name.endswith(".manifest"):
        for match in WINDOWS_IDENTITY.finditer(source):
            yield match.start("value"), "assemblyversion", match["value"], match["value"]
    if name.endswith(".schema.json"):
        for match in SCHEMA_PROPERTY.finditer(source):
            for key in ("const", "minimum", "maximum", "enum"):
                found = json_at(source, (key,), match.end())
                if found:
                    value, offset = found
                    options = value if type(value) is list else [value]
                    for option in options:
                        if type(option) in (int, str):
                            yield offset, match["field"].lower(), str(option), str(option)
    for match in POSITIONAL_PATTERN.finditer(source):
        yield match.start("value"), "formatversion", match["value"], match["value"]
    for match in DOMAIN_PATTERN.finditer(source):
        ordinals = [int(value) for value in match.groups() if value is not None]
        tail = re.search(r"/(\d+)$", match[0])
        if tail:
            ordinals.append(int(tail[1]))
        yield match.start(), "domain", str(max(ordinals)), match[0]


def dynamic_markers(path, source):
    suffix = PurePosixPath(path).suffix
    if suffix not in CODE_SUFFIXES:
        return
    tokens = list((PY_STYLE if suffix == ".py" else C_STYLE).finditer(source))
    strings = iter(tokens)
    string = next(strings, None)
    external = list(re.finditer(EXTERNAL_FIELDS[path], source)) if path in EXTERNAL_FIELDS else ()
    for match in DYNAMIC_FIELD.finditer(source):
        start = match.start("field")
        while string and string.end() <= start:
            string = next(strings, None)
        if string and string.start() < start < string.end() and (
                string.start() != start - 1 or string.end() != match.end("field") + 1):
            continue
        if any(item.start() <= start < item.end() for item in external):
            continue
        field = match["field"].lower()
        prefix = source[source.rfind("\n", 0, match.start()) + 1:match.start()]
        constant = re.search(r"\bconst\b", prefix)
        value = match["value"].strip()
        if field == "version" and not constant:
            continue
        offset = match.start("value")
        # Runtime package/host version fields also carry versions read from manifests and requests.
        if re.fullmatch(PRODUCT_FIELD, field, re.IGNORECASE) and not constant and not re.match(r"""[\d"']""", value):
            continue
        if value.startswith("{") and match["operator"] == ":" and path.endswith(".generated.ts"):
            continue
        # Object and type shapes are scanned by their own literal markers.
        if match["operator"] == ":" and re.fullmatch(r"(?:string|number|boolean|unknown|any|never)(?:\[\])?", value):
            continue
        literal = re.match(QUOTED + r"|(?:-?\d+(?:\.\d+)*)\b", source[offset:])
        if literal and literal_end(source, offset + literal.end()):
            continue
        yield offset, field, "", re.sub(r"\s+", " ", match["value"]).strip()
    starts = {token.start() for token in tokens}
    for match in DOMAIN_JOIN.finditer(source):
        if match.start() not in starts:
            continue
        # A suffix appended after a complete ordinal does not construct the ordinal.
        prefix = match["prefix"]
        following = source[match.end():]
        formed = DOMAIN_PATTERN.search('"' + prefix + '"')
        literals = JOINED_STRINGS.match(following)
        tail = "".join(value[1:-1] for value in re.findall(QUOTED, literals[0])) if literals else ""
        combined = DOMAIN_PATTERN.search('"' + prefix + tail + '"')
        if formed and (not combined or formed[0] == combined[0]):
            continue
        if combined or re.search(r"[-./_]v$", prefix) or re.match(r"(?i)(?:format|schema|protocol)?version\b", following):
            expression = source[match.start():match.end() + (literals.end() if literals else 0)]
            yield match.start(), "domain", "", re.sub(r"\s+", " ", expression).strip()


def above_initial(field, value, source):
    numeric = re.fullmatch(r"v?(-?\d+(?:\.\d+)*)(?:-[a-zA-Z0-9.-]+)?", value)
    if not numeric:
        return None
    numbers = tuple(int(part) for part in numeric[1].split("."))
    product = {"packageversion": (0, 5, 0), "minhostversion": (0, 18, 0), "hostversion": (0, 18, 0),
               "productversion": (0, 18, 0), "sdkversion": (0, 1, 0), "fileversion": (0, 18, 0, 0),
               "assemblyversion": (0, 18, 0, 0)}
    if field == "version" and len(numbers) > 1:
        return None
    if field == "version" and numbers > (1,) and not QUOTED_FORMAT.search(source):
        return "VERSION_OWNER_UNKNOWN"
    if numbers > product.get(field, (1,)):
        return "NEW_VERSION_ABOVE_INITIAL"
    return None


def scan(policy, paths, read, *, prior=None, covered=()):
    errors = []
    for path in sorted(paths):
        name = PurePosixPath(path)
        if path in PROTECTED or "tests" in name.parts or name.suffix not in SOURCE_SUFFIXES:
            continue
        data = read(path)
        if data is None:
            continue
        source = code_source(path, data.decode("utf-8"))
        found = sorted(set(markers(path, source)) | set(dynamic_markers(path, source)))
        candidates = {}
        for offset, field, ordinal, value in found:
            code = above_initial(field.lower(), ordinal, source) if ordinal else "VERSION_OWNER_UNKNOWN"
            if code:
                line = source.count("\n", 0, offset) + 1
                if (path, line, value) not in covered:
                    candidates[(offset, field, value)] = (line, code)
        if not candidates:
            continue
        old = prior(path) if prior else None
        old_source = code_source(path, old.decode("utf-8")) if old else ""
        existing = Counter((field, value) for _, field, _, value in
                           set(markers(path, old_source)) | set(dynamic_markers(path, old_source)))
        for offset, field, _, value in found:
            if existing[field, value]:
                existing[field, value] -= 1
                continue
            if (location := candidates.get((offset, field, value))) is not None:
                line, code = location
                errors.append(diagnostic(policy, code, path, line, new=value, affected=[field, path]))
    return errors


def read_policy(data):
    policy = json.loads(data)
    if not isinstance(policy["declarations"], list) or not policy["declarations"]:
        raise ValueError("The version policy requires owned declarations")
    return policy


def check_view(policy, paths, read, scan_paths, prior=None):
    errors, covered = declaration_errors(policy, read)
    if "extensionManifests" in policy:
        actual = {path for path in paths if EXTENSION_PATH.fullmatch(path)}
        declared = set(policy["extensionManifests"])
        for path in sorted(declared ^ actual):
            code = "VERSION_DECLARATION_MISSING" if path in declared else "VERSION_OWNER_UNKNOWN"
            errors.append(diagnostic(policy, code, path, old=path if path in declared else None,
                                     new=path if path in actual else None))
    return errors + scan(policy, scan_paths, read, prior=prior, covered=covered)


def commit(view, value):
    if value is None or not re.fullmatch(r"[a-fA-F0-9]{40}|[a-fA-F0-9]{64}", value):
        return None
    result = view.git("rev-parse", "--verify", value + "^{commit}", optional=True)
    return result.decode("ascii").strip() if result else None


def approved(root, record_path, repository, base, head, target, paths, *, bootstrap=False):
    if record_path is None or record_path.resolve().is_relative_to(root.resolve()):
        return False
    try:
        record = json.loads(record_path.read_bytes())
        return (record["repository"] == repository and record["base"] == base and record["head"] == head
                and record["target"] == target and set(record["paths"]) == set(paths)
                and record.get("bootstrap", False) is bootstrap
                and bool(record["approver"].strip()) and bool(record["reason"].strip()))
    except (OSError, ValueError, KeyError, TypeError, AttributeError):
        return False


def inspect_ci(root, base, head, target, approval, identity):
    disk = GitView(root)
    base, head = commit(disk, base), commit(disk, head)
    if not base or not head:
        return [diagnostic(identity, "VERSION_BASE_UNAVAILABLE", POLICY, new="Missing CI commit")]
    base_view = GitView(root, base)
    baseline = base_view.read(POLICY)
    bootstrap = base_view.read(ENGINE) is None
    ancestor = disk.git("merge-base", base, head, optional=True)
    if not ancestor or (baseline is None and not bootstrap):
        return [diagnostic(identity, "VERSION_BASE_UNAVAILABLE", POLICY, old=base)]
    policy = identity if bootstrap else read_policy(baseline)
    merge_base = ancestor.decode("ascii").strip()
    if target is not None:
        target = commit(disk, target)
        if not target:
            return [diagnostic(policy, "VERSION_BASE_UNAVAILABLE", POLICY, new="Missing CI target commit")]
        parents = disk.git("show", "-s", "--format=%P", target).decode("ascii").split()
        if (target == head and merge_base != base) or (target != head and parents != [base, head]):
            return [diagnostic(policy, "VERSION_BASE_UNAVAILABLE", POLICY, old=[base, head], new=parents)]
    elif merge_base == base:
        target = head
    else:
        merged = disk.git("merge-tree", "--write-tree", base, head, optional=True)
        if not merged:
            return [diagnostic(policy, "VERSION_BASE_UNAVAILABLE", POLICY, new="No conflict-free CI merge tree")]
        target = merged.decode("ascii").splitlines()[0]
    pr_view, target_view = GitView(root, head), GitView(root, target)
    ancestor_view = GitView(root, merge_base)
    changed = [path for path in PROTECTED if (ancestor_view.read(path) != pr_view.read(path)
                                             or base_view.read(path) != target_view.read(path))]
    if bootstrap:
        candidate = target_view.read(POLICY)
        pr_policy = pr_view.read(POLICY)
        if candidate is None or candidate != pr_policy or target_view.read(ENGINE) != pr_view.read(ENGINE) or pr_view.read(ENGINE) is None:
            return [diagnostic(identity, "VERSION_BASE_UNAVAILABLE", POLICY, old=base)]
        policy = read_policy(candidate)
        if not approved(root, approval, policy["repository"], base, head, target, changed, bootstrap=True):
            return [diagnostic(policy, "VERSION_BASE_UNAVAILABLE", POLICY, old=base)]
        paths = target_view.paths()
        errors = check_view(policy, paths, target_view.read, paths, base_view.read)
        if target != head:
            paths = pr_view.paths()
            pr_errors = check_view(policy, paths, pr_view.read, paths, ancestor_view.read)
            errors.extend(error for error in pr_errors if error not in errors)
        return errors
    if changed:
        if not approved(root, approval, policy["repository"], base, head, target, changed):
            return [diagnostic(policy, "VERSION_POLICY_CHANGED", path, old=base, new=target) for path in changed]
        policy = read_policy(target_view.read(POLICY))
    target_paths = target_view.paths()
    errors = check_view(policy, target_paths, target_view.read, target_view.changes(base, target_paths), base_view.read)
    if target != head:
        pr_paths = pr_view.paths()
        pr_changes = pr_view.changes(merge_base, pr_paths | ancestor_view.paths())
        pr_baseline = ancestor_view.read(POLICY)
        if changed or pr_baseline:
            pr_policy = policy if changed else read_policy(pr_baseline)
            pr_errors, pr_covered = declaration_errors(pr_policy, pr_view.read)
        else:
            pr_errors, pr_covered = [], set()
        pr_errors = [error for error in pr_errors if error["path"] in pr_changes]
        pr_errors += scan(policy, pr_changes, pr_view.read, prior=ancestor_view.read, covered=pr_covered)
        reported = {(error["code"], error["path"], error["new"]) for error in errors}
        errors.extend(error for error in pr_errors if (error["code"], error["path"], error["new"]) not in reported)
    return errors


def inspect(root, *, mode="working-tree", base=None, head=None, target=None, approval=None, frozen=None, full=False):
    root = Path(root)
    identity = {"repository": root.name, "cycle": "0.18.0-unreleased"}
    try:
        disk = GitView(root)
        if mode == "ci":
            # Only the pinned base policy supplies CI identity and expected versions.
            return inspect_ci(root, base, head, target, approval, identity)
        view = GitView(root, ":" if mode == "staged" else None)
        baseline = None if frozen is not None else disk.git("rev-parse", "--verify", "HEAD", optional=True)
        prior = GitView(root, baseline.decode("ascii").strip()) if baseline else None
        trusted = prior.read(POLICY) if prior else None
        policy = read_policy(trusted or view.read(POLICY))
        identity = policy
        if prior and trusted:
            changed = [path for path in PROTECTED if (old := prior.read(path)) is not None and old != view.read(path)]
            if changed:
                return [diagnostic(policy, "VERSION_POLICY_CHANGED", path, old=prior.revision, new=mode) for path in changed]
        paths = view.paths() if frozen is None else set(frozen)
        scan_paths = paths if frozen is not None or full else view.changes(prior.revision if prior else None, paths)
        return check_view(policy, paths, view.read, scan_paths, prior.read if prior and not full else None)
    except (OSError, ValueError, KeyError, TypeError, re.error) as error:
        return [diagnostic(identity, "VERSION_BASE_UNAVAILABLE", POLICY, new=str(error))]


def escape_annotation(value):
    return str(value).replace("%", "%25").replace("\r", "%0D").replace("\n", "%0A")


def emit(errors, *, as_json=False):
    for item in errors:
        message = (f"{item['code']} [{item['id']}] {item['old']!r} -> {item['new']!r}. "
                   f"{item['instruction']}")
        annotation_path = escape_annotation(item["path"]).replace(",", "%2C").replace(":", "%3A")
        print(f"{item['path']}:{item['line']}: {message}", file=sys.stderr)
        print(f"::error file={annotation_path},line={item['line']}::{escape_annotation(message)}", file=sys.stderr)
    if as_json or errors:
        print(json.dumps(errors, ensure_ascii=False), flush=True)
    else:
        print("version guard: PASS", flush=True)
    return int(bool(errors))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mode", choices=("working-tree", "staged", "ci"), default="working-tree")
    parser.add_argument("--base")
    parser.add_argument("--head")
    parser.add_argument("--target", help="Verified merge commit with base/head as ordered parents")
    parser.add_argument("--approval", type=Path, help="Maintainer-provisioned authorization record outside the source tree")
    parser.add_argument("--root", type=Path, default=Path(__file__).resolve().parents[1])
    parser.add_argument("--json", action="store_true")
    args = parser.parse_args()
    if args.mode != "ci" and any((args.base, args.head, args.target, args.approval)):
        parser.error("--base, --head, --target and --approval require --mode ci")
    return emit(inspect(args.root, mode=args.mode, base=args.base, head=args.head, target=args.target,
                        approval=args.approval), as_json=args.json)


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
    raise SystemExit(main())
