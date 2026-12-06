"""Check owned version declarations and detect new version markers offline."""
import argparse
import ast
from collections import Counter, defaultdict
from hashlib import sha256
import json
from pathlib import Path, PurePosixPath
import re
import subprocess
import sys
from xml.etree import ElementTree

PROTECTED = POLICY, ENGINE, WORKFLOW = ("tooling/version-policy.json", "tooling/version_guard.py", ".github/workflows/ci.yml")
CODE_SUFFIXES = frozenset((".cs", ".py", ".ts", ".tsx", ".js", ".mjs", ".cjs", ".vue"))
SOURCE_SUFFIXES = CODE_SUFFIXES | {".json", ".csproj", ".props", ".manifest", ".iss", ".sql"}
EXTENSION_PATH = re.compile(r"plugins/(?:managed|specialized)/[^/]+/extension\.json")
INSTRUCTION = ("暂停本次版本变更。严禁静默升级或在开发期频繁升版；请立即向用户说明拟升级的版本位点、"
               "变更原因及影响范围，获得明确授权后再决定后续操作。")
FORMAT_FIELD = (r"(?:[a-z]*(?:format|schema|storage|snapshot|protocol|receipt|registry|manifest|contract|abi"
                r"|config|index|backup|checkpoint|journal|draft|payload|envelope|exchange|state|bundle)_?Version"
                r"|readerProtocol|uiAbi|user_version)")
PRODUCT_FIELD = r"(?:packageVersion|minHostVersion|hostVersion|productVersion|sdkVersion)"
VERSION_FIELD = FORMAT_FIELD + "|" + PRODUCT_FIELD + "|version"
FIELD_END = r"""(?:\\?["'](?:\]|\))?)?"""
ORDERED = {"<": ">", "<=": ">=", ">": "<", ">=": "<="}
OPERATOR = r"\s*(?P<op>!==|===|!=|==|[<>]=?|=|:|\bis(?:\s+not)?\b|,)\s*"
NUMBER = r"-?\d+(?:\.\d+)*(?:-[a-zA-Z0-9.-]+)?"
DOMAIN_PREFIX = (r"nexus[./_-][a-zA-Z0-9._/-]*?|windows-user-dpapi-utf8|payload-manifest|no-store-change"
                 r"|single-delta|transaction-recovery|/?control|win-x64-en-zh")
DOMAIN = (r"(?P<base>" + DOMAIN_PREFIX + r")(?:[-._/]v(?P<ordinal>\d+)(?!\w|\.\d)"
          r"|/(?P<entropy>\d+)(?=[:/\\\"'\x60]))(?:/(?P<tail>\d+)(?=[:/\\\"'\x60]))?(?:[-!][a-zA-Z0-9-]*)?")
DOMAIN_PATTERN = re.compile(r"""(?<=["'\x60])""" + DOMAIN, re.IGNORECASE)
FIELD_PATTERN = re.compile(
    r"\b(?P<field>" + VERSION_FIELD + ")" + FIELD_END
    + OPERATOR + r"""(?:\\?["'])?(?P<value>""" + NUMBER + r""")(?![\w.])""", re.IGNORECASE)
RECEIVER = r"""(?P<receiver>[\w.]+)(?:\.|\[\s*(?=["']))"""
REVERSE_RANGE = re.compile(
    r"""(?<![\w.])(?:["'])?(?P<value>""" + NUMBER + r""")["']?\s*(?P<op>[<>]=?)\s*"""
    + "(?:" + RECEIVER + r""")?["']?(?P<field>""" + VERSION_FIELD + r")\b" + FIELD_END, re.IGNORECASE)
SCHEMA_PROPERTY = re.compile(r'"(?P<field>' + VERSION_FIELD + r'|installationGeneration)"\s*:\s*(?=\{)',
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
EXTERNAL_SEMVER = r"""["']?\d+(?:\.\d+)+["']?"""
EXTERNAL_FIELDS = {
    # External protocol dates, request values, and existing runtime projections.
    "global.json": r'"version":\s*' + EXTERNAL_SEMVER,
    "apps/desktop/runtime-lock.json": r'"version":\s*' + EXTERNAL_SEMVER,
    "sdk/frontend/build.mjs": r'\bversion\s*!==\s*' + EXTERNAL_SEMVER,
    "tooling/sdk_frontend_surface.mjs": r'\bversion\s*!==\s*' + EXTERNAL_SEMVER,
    "tooling/sdk_packages.py": r'\bversion"\]\s*!=\s*' + EXTERNAL_SEMVER,
    "tooling/sdk_refresh.py": r'\bversion"\]\s*!=\s*' + EXTERNAL_SEMVER,
    "tooling/runtime-dependencies.json": r'"version":\s*' + EXTERNAL_SEMVER,
    "tooling/installer_lifecycle.py": r"\bversion'\]\s*!=\s*" + EXTERNAL_SEMVER,
    "tooling/build_frontend.mjs": r'\bversion\s*!==\s*' + EXTERNAL_SEMVER,
    "tooling/frontend_syntax.mjs": r'\bversion\s*!==\s*' + EXTERNAL_SEMVER,
    "src/platform/Windows/StartupTaskXml.cs": r'\bXAttribute\("version",\s*' + EXTERNAL_SEMVER,
    "src/platform/Storage/Files/RuntimeInstanceIdentity.cs": r'\bDataFormatVersion = RuntimeLayout\.DataFormatVersion\b',
    "tooling/dotnet_bundle.py": r"\bbundleVersion':\s*" + EXTERNAL_SEMVER,
    "tooling/build_inputs.py": r'"version":\s*platform\.python_version\(\)',
    "tooling/dotnet_sdk.py": r"'version':\s*version\b",
    "tooling/plugin_release_assemble.py": r'"version":\s*manifest\["packageVersion"\]',
    "tooling/plugin_release_catalog.py": r'"version":\s*current\b',
    "tooling/plugin_release_plan.py": r'"version":\s*manifest\["packageVersion"\]',
    "tooling/plugin_release_publish.py": r'"version":\s*declaration\["version"\]',
    "tooling/slice_inputs.py": r"'sdkVersion':\s*version\b",
    "src/platform/Extensions/StoreTrustPolicy.cs": r'\b(?:HostVersion = hostVersion|SdkVersion = sdkVersion);',
    "src/platform/Extensions/Activation/PayloadMetadataCapacity.cs": r"\bpackageVersion = new string\('v', 80\)",
    "src/platform/Installation/InstallerIdentityPublication.cs":
        r'\bProductVersion = InstallerTargetManifest\.Read\(frame\)\.ProductVersion\b',
    "src/platform/Installation/InstallationUpdateCheckpoint.cs": r'\bProductVersion = update\.HostVersion\b',
    "src/platform/Installation/InstallerTransition.cs": r'\bProductVersion = payload\.Manifest\.HostVersion\b',
    "apps/web/src/pages/plugin-catalog.ts":
        r"\bversion:\s*(?:view\.value === 'installed' \? state\?\.packageVersion\b|item\.packageVersion\b)",
    "apps/host/Control/Mcp/McpControl.cs":
        r'private const string Version = "\d{4}-\d{2}-\d{2}";|\bprotocolVersion = Version\b',
    "plugins/managed/game-activities/src/Domain/SraFeed.cs": r'Text\(root,\s*"version",\s*\d+\)',
    "plugins/managed/game-checkin/src/Application/TajiduoAuthentication.cs":
        r'\["sdkVersion"\]\s*=\s*"\d+(?:\.\d+)+"|\[seconds \? "versionCode" : "version"\]\s*=\s*"\d+"',
    "plugins/managed/game-checkin/src/Application/KuroCheckIn.cs": r'\["version"\]\s*=\s*' + EXTERNAL_SEMVER,
    "plugins/managed/game-checkin/src/Domain/SklandDeviceCodec.cs": r'\["version"\]\s*=\s*' + EXTERNAL_SEMVER,
    "plugins/managed/maa-framework/adapter/discovery.js": r'\bconfig\.version\s*!==\s*' + EXTERNAL_SEMVER,
    "plugins/managed/maa-framework/src/Application/MaaProjectDiscovery.cs": r'\bversion"\)\s*!=\s*' + EXTERNAL_SEMVER,
    "plugins/managed/maa-framework/src/Domain/MaaProjectImport.cs": r'\bversion"\)\s*!=\s*' + EXTERNAL_SEMVER,
    "plugins/specialized/maaend/adapter/discovery.js": r'\bdocument\.version\s*!==\s*' + EXTERNAL_SEMVER,
    "plugins/specialized/maaend/adapter/model.js": r'\bdocument\.version\s*!==\s*' + EXTERNAL_SEMVER,
    # The bootstrap reader checks the immutable legacy catalog Git object.
    "tooling/plugin_release_bootstrap.py": r'\bcatalog\["schemaVersion"\]\s*==\s*2\b',
    "plugins/managed/maa-framework/frontend/src/editor.ts":
        r'\bconst version = this\.draft\.version[;,]|\bversion:\s*0,\s*advanced:\s*false\b',
    "plugins/managed/maa-framework/frontend/src/maa-import.ts": r'\bconst version = this\.version\(\)[;,]',
    "plugins/managed/maa-framework/frontend/src/ordinary-profile.ts": r'\bschemaVersion: profile\.schemaVersion,',
}

QUOTED = r"""(?:"(?:\\.|[^"\\\r\n])*"|'(?:\\.|[^'\\\r\n])*')"""
MULTILINE = r"""(?:"{3,}[\s\S]*?"{3,}|'{3}[\s\S]*?'{3})"""
C_STYLE = re.compile(
    MULTILINE + r"""|@"(?:""|[^"])*"|`(?:\\.|[^`\\])*`|""" + QUOTED
    + r"|(?P<comment>//[^\n]*|/\*[\s\S]*?\*/)")
PY_STYLE = re.compile(MULTILINE + "|" + QUOTED + r"|(?P<comment>#[^\n]*)")
VUE_STYLE = re.compile(C_STYLE.pattern.replace("(?P<comment>", r"(?P<comment><!--[\s\S]*?-->|"))
RHS_END = re.compile(r"[ \t]*(?:as\s+const\b[ \t]*)?(?:[;,)}\]]|$|\n(?!\s*[+*/%&|^?.-]))")
DYNAMIC_FIELD = re.compile(
    r"\b(?P<field>" + VERSION_FIELD + r"""|installationGeneration)"""
    + r"""(?:"\]|'\]|["'])?\s*(?P<operator>=(?!=|>)|:)\s*(?P<value>[^\n;,})]+)""", re.IGNORECASE)
DOMAIN_JOIN = re.compile(
    r"""["'\x60](?P<prefix>(?:nexus[./_-]|/?control/|windows-user-dpapi-utf8|payload-manifest)[a-zA-Z0-9._/-]*)"""
    r"""(?:\$?\{|["'\x60][ \t]*\\?\s*(?:\+[ \t]*\s*|(?=["'])))""", re.IGNORECASE)
JOINED_STRINGS = re.compile(r"""["'][a-zA-Z0-9._/-]+["'](?:\s*(?:\+\s*|\\\s*)?["'][a-zA-Z0-9._/-]+["'])*""")

def code_source(path, source):
    suffix = PurePosixPath(path).suffix
    if suffix not in CODE_SUFFIXES:
        return source
    return {".py": PY_STYLE, ".vue": VUE_STYLE}.get(suffix, C_STYLE).sub(
        lambda match: re.sub(r"[^\n]", " ", match[0]) if match["comment"] is not None else match[0], source)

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
        if self.revision is None:
            raw = self.git("ls-files", "--cached", "--others", "--exclude-standard", "-z")
            return {path for path in raw.decode().split("\0") if path and (self.root / path).is_file()}
        args = ("ls-files", "--cached", "-z") if self.revision == ":" else ("ls-tree", "-rz", "--name-only", self.revision)
        return set(self.git(*args).decode().split("\0")) - {""}

    def read(self, path):
        if self.revision is None:
            source = self.root / path
            return source.read_bytes() if source.is_file() else None
        object_name = ":" + path if self.revision == ":" else self.revision + ":" + path
        return self.git("show", object_name, optional=True)

    def changes(self, base, paths):
        args = (base,) if self.revision is None else ("--cached", base) if self.revision == ":" else (base, self.revision)
        raw = self.git("diff", "--name-only", "--no-renames", "-z", *args)
        if self.revision is None:
            raw += self.git("ls-files", "--others", "--exclude-standard", "-z")
        return paths.intersection(raw.decode().split("\0"))

def json_at(source, keys, position=0):
    """Return the value and position at an object path while skipping sibling values."""
    position = re.compile(r"\s*").match(source, position).end()
    for key in keys:
        if source[position:position + 1] != "{":
            return None
        position, found = JSON_DELIMITER.match(source, position).end(), None
        while source[position] != "}":
            member, end = JSON_DECODER.raw_decode(source, position)
            position = JSON_DELIMITER.match(source, end).end()
            _, end = JSON_DECODER.raw_decode(source, position)
            if member == key:
                if found is not None:
                    raise ValueError("Duplicate JSON version path: " + "/".join(keys))
                found = position
            if not (separator := JSON_DELIMITER.match(source, end)):
                break
            position = separator.end()
        if (position := found) is None:
            return None
    return JSON_DECODER.raw_decode(source, position)[0], position

def diagnostic(policy, code, path, line=1, *, identifier=None, old=None, new=None, affected=None):
    return dict(code=code, repository=policy["repository"], cycle=policy["cycle"], id=identifier or code.lower(),
                path=path, line=line, old=old, new=new, affected=affected or [path],
                requiredAction="STOP_AND_ASK_USER", instruction=INSTRUCTION)

ANCHOR_KINDS = ("json", "xml", "ini", "constant")

def anchor_values(source, anchor):
    if "json" in anchor:
        return [found] if (found := json_at(source, anchor["json"])) else []
    if "xml" in anchor:
        document = ElementTree.fromstring(source)
        for element in document.iter():
            element.tag = element.tag.rsplit("}", 1)[-1]
        selector = anchor["xml"]
        offset = re.search(r"<" + re.escape(selector[-1].split("[", 1)[0]) + r"\b", source)
        attribute = anchor.get("attribute")
        return [(element.get(attribute) if attribute else (element.text or "").strip(),
                 offset.end() if offset else 0) for element in document.findall("./" + "/".join(selector))]
    if "ini" in anchor:
        section, key = map(re.escape, anchor["ini"])
        body = re.search(r"^\[" + section + r"\][^\n]*\n(?P<body>[^\n]*(?:\n(?!\[)[^\n]*)*)", source, re.MULTILINE)
        pattern = r"^[ \t]*" + key + r"[ \t]*=[ \t]*(?P<value>[^\r\n]*)"
        return [(m["value"].strip(), body.start("body") + m.start("value"))
                for m in re.finditer(pattern, body["body"], re.MULTILINE | re.IGNORECASE)] if body else []
    pattern = r"\bconst\s+(?:\w+\s+)?" + re.escape(anchor["constant"]) + r"\s*=\s*(?P<value>" + QUOTED + r"|-?\d+)"
    return [(ast.literal_eval(match["value"]), match.start("value"))
            for match in re.finditer(pattern, source) if RHS_END.match(source, match.end())]

def declaration_errors(policy, read):
    versions = policy["versions"]
    errors, covered, matching, mismatches = [], set(), set(), []
    anchors = policy["anchors"].copy()
    for path in policy.get("extensionManifests", []):
        anchors.extend(dict(path=path, version=version, json=[key])
                       for version, key in (("package", "packageVersion"), ("minHost", "minHostVersion")))
        data = read(path)
        if data and json_at(data.decode(), ("frontend",)):
            anchors.append(dict(path=path, version="sdk", json=["frontend", "sdkVersion"]))
    for anchor in anchors:
        path, version = anchor["path"], anchor["version"]
        source = code_source(path, (read(path) or b"").decode())
        expected = versions[version]
        if "template" in anchor:
            expected = anchor["template"].replace("{version}", str(expected))
        try:
            values = anchor_values(source, anchor) if source else []
        except (ValueError, SyntaxError, ElementTree.ParseError) as error:
            errors.append(diagnostic(policy, "VERSION_DECLARATION_MISSING", path, old=expected, new=str(error)))
            continue
        if len(values) != 1:
            code = "VERSION_OWNER_UNKNOWN" if values else "VERSION_DECLARATION_MISSING"
            errors.append(diagnostic(policy, code, path, old=expected, new=len(values) if values else None))
            continue
        value, offset = values[0]
        covered.add((path, offset + (source[offset:offset + 1] in ("'", '"')), str(value)))
        if type(value) is type(expected) and value == expected:
            matching.add(version)
        else:
            mismatches.append((version, path, source.count("\n", 0, offset) + 1, expected, value))
    for version, path, line, expected, value in mismatches:
        codes = ("VERSION_CHANGE_REQUIRES_APPROVAL", "VERSION_PROJECTION_MISMATCH")
        codes = codes if version in matching else codes[:1]
        errors.extend(diagnostic(policy, code, path, line, identifier=version, old=expected, new=value) for code in codes)
    return errors, covered

ROUTE = re.compile(r"""(?<![\w.-])/?control/v(?P<ordinal>\d+)(?P<tail>[^"'\x60?#\s]*)""", re.IGNORECASE)
PRODUCT_VERSION_KEYS = {
    "packageversion": "package", "minhostversion": "minHost", "hostversion": "product",
    "productversion": "product", "sdkversion": "sdk", "sdkassembly": "sdk",
    "fileversion": "assembly", "assemblyversion": "assembly", "uiabi": "uiAbi",
    "uiabiversion": "uiAbi", "abiversion": "uiAbi", "user_version": "storageUserVersion",
    "generation": "installationGeneration", "installationgeneration": "installationGeneration",
}
SDK_ASSEMBLY = re.compile(r"\bNexusPipeline\.Extensibility,Version=(?P<value>" + NUMBER + r")")
INSTALLATION_POSITION = re.compile(
    r"""\bInstallationIdentity\(\s*["']nexus\.installation["']\s*,\s*\d+\s*,\s*["'](?P<value>v\d+)["']""")
OWNED_PROJECTIONS = {
    "apps/web/src/app/AppNavigation.vue": (("hostversion", r"\bhostVersion\s*\|\|\s*'"),),
    "apps/web/src/pages/diagnostic-copy.ts": (("hostversion", r"\bHost\s+"), ("sdkversion", r"\bSDK\s+")),
    "src/platform/Extensions/ExtensionReleaseTrust.cs": (("sdkversion", r'\bdevelopFloor,\s*[\w.]+,\s*"'),),
    "tooling/asset_qualification.py": (("assemblyversion", r"\bversion\.stdout\.strip\(\)\s*!=\s*b'"),),
    "tooling/sdk_packages.py": (("sdkversion", r"\bnexuspipeline-extension-sdk-"),),
    "plugins/managed/maa-framework/src/Application/MaaProgramInputs.cs": (("minhostversion", r'\["PI_CLIENT_VERSION"\]\s*=\s*"'),),
}
SQLITE_PRAGMA = re.compile(r"\bPRAGMA\s+user_version\s*=\s*(?P<value>[^;\s]+)\s*;", re.IGNORECASE)
APPLICATION_MANIFEST = "tooling/application_manifest.py"

def manifest_projections(source):
    module = ast.parse(source)
    functions = [node for node in module.body if isinstance(node, ast.FunctionDef)]
    if any(isinstance(node, ast.Name) and isinstance(node.ctx, ast.Store) and node.id == "product_version"
           for node in ast.walk(module)):
        return False
    checks = {
        "product_version": {"name": "'Directory.Build.props'", "data": "(root / name).read_bytes()",
                            "version": "ET.fromstring(data).findtext('./PropertyGroup/Version')"},
        "create_manifest": {"version": "product_version(root, source_rows)"},
    }
    for name, required in checks.items():
        if len(matches := [function for function in functions if function.name == name]) != 1:
            return False
        nodes = list(ast.walk(matches[0]))
        stores = Counter(node.id for node in nodes if isinstance(node, ast.Name) and not isinstance(node.ctx, ast.Load))
        assignments = {node.targets[0].id: ast.unparse(node.value) for node in matches[0].body
                       if isinstance(node, ast.Assign) and len(node.targets) == 1 and isinstance(node.targets[0], ast.Name)}
        if any(stores[key] != 1 or assignments.get(key) != value for key, value in required.items()):
            return False
        if name == "product_version" and [ast.unparse(n.value) for n in nodes if isinstance(n, ast.Return)] != ["version"]:
            return False
    projections = [(n.arg, ast.unparse(n.value)) for n in nodes if isinstance(n, ast.keyword)
                   and n.arg in ("hostVersion", "productVersion")]
    return sorted(projections) == [("hostVersion", "version"), ("productVersion", "version")]

def copied_product_version(field, source, offset):
    if not re.fullmatch(PRODUCT_FIELD, field, re.IGNORECASE):
        return False
    access = r"""[\w$]+(?:\??\.[\w$]+)*(?:\??\."""
    access += re.escape(field) + r"""|\[["']""" + re.escape(field) + r"""["']\])"""
    match = re.match(r"(?:stringValue\(" + access + r"\)|" + access + ")", source[offset:], re.IGNORECASE)
    return match and RHS_END.match(source, offset + match.end())

def schema_markers(source):
    for match in SCHEMA_PROPERTY.finditer(source):
        field = match["field"].lower()
        for key in ("const", "default", "minimum", "maximum", "enum"):
            if (found := json_at(source, (key,), match.end())) is None:
                continue
            value, offset = found
            for option in (value if type(value) is list else [value]):
                if type(option) in (int, str):
                    yield offset, field + (":read" if key == "enum" else ""), str(option), str(option)

def markers(path, source):
    file = PurePosixPath(path)
    name = file.name
    if name in ("package-lock.json", "package.json"):
        field = "sdkversion" if path.startswith("sdk/") else "ownpackageversion"
        locations = [("version",)] if name == "package.json" else [("version",), ("packages", "", "version")]
        for value, offset in filter(None, (json_at(source, location) for location in locations)):
            yield offset, field, str(value), str(value)
        # Dependency versions in npm locks are external. Their two root projections are owned.
        return
    external = list(re.finditer(EXTERNAL_FIELDS.get(path, r"(?!)"), source))
    sdk_assembly = {match.start("value") for match in SDK_ASSEMBLY.finditer(source)}
    patterns = (FIELD_PATTERN, GENERATION_PATTERN, XML_PATTERN, REVERSE_RANGE)
    for pattern in patterns if file.suffix in CODE_SUFFIXES else patterns[:-1]:
        for match in pattern.finditer(source):
            field, value = match["field"].lower(), match["value"]
            if any(item.start() <= match.start() < item.end() for item in external):
                continue
            if (field in ("version", "manifestversion") and file.suffix == ".manifest"
                    or field == "version" and file.suffix in (".csproj", ".props") and pattern == FIELD_PATTERN):
                continue
            offset = match.start("value")
            if offset in sdk_assembly:
                field = "sdkassembly"
            elif pattern == XML_PATTERN and field == "version":
                field = "sdkversion" if path.startswith("sdk/") else "ownpackageversion"
            if pattern == GENERATION_PATTERN:
                value = "v" + value
            if pattern == FIELD_PATTERN and field == "version" and "." in value:
                sdk = path.startswith("sdk/") or path == "tooling/contract_codegen.py"
                field = "sdkversion" if sdk else "ownpackageversion"
            if (op := match.groupdict().get("op")) in ORDERED and file.suffix in CODE_SUFFIXES:
                field += ":" + (ORDERED[op] if pattern == REVERSE_RANGE else op)
            yield offset, field, value, value
    projections = [(INSTALLATION_POSITION, "installationgeneration")]
    if file.suffix == ".manifest":
        projections.append((WINDOWS_IDENTITY, "assemblyversion"))
    for pattern, field in projections:
        for match in pattern.finditer(source):
            yield match.start("value"), field, match["value"], match["value"]
    if file.suffix == ".json" or name.endswith(".generated.ts"):
        yield from schema_markers(source)
    for match in POSITIONAL_PATTERN.finditer(source):
        yield match.start("value"), "positional:" + match["field"], match["value"], match["value"]
    for match in DOMAIN_PATTERN.finditer(source):
        if not ROUTE.match(match[0]):
            yield match.start(), "domain", match[0], match[0]
    for match in ROUTE.finditer(source):
        tail = match["tail"]
        valid = (not tail or tail.startswith("/")) and not re.search(r"(?:\\|%|//|/(?:\.|\.\.)(?:/|$))", tail)
        yield match.start(), "route", match["ordinal"] if valid else "", "/" + match[0].lstrip("/")
    if path in ("tooling/release_check.py", "tooling/release_publish.py"):
        for match in re.finditer(r"""(?:["']v(\d+\.\d+\.\d+(?:-[\w.-]+)?)["']|NexusPipeline-v(\d+\.\d+\.\d+)(?=-win-x64-))""", source):
            value = match[match.lastindex]
            yield match.start(match.lastindex), "productversion", value, value
    for field, prefix in OWNED_PROJECTIONS.get(path, ()):
        for match in re.finditer(prefix + r"(?P<value>" + NUMBER + r")(?![\w.])", source):
            yield match.start("value"), field, match["value"], match["value"]
    for match in SQLITE_PRAGMA.finditer(source):
        if match["value"] != "{Version}":
            value = match["value"]
            yield match.start("value"), "user_version", value if value.isdecimal() else "", value

def dynamic_markers(path, source):
    suffix = PurePosixPath(path).suffix
    if suffix not in CODE_SUFFIXES:
        return
    tokens = list((PY_STYLE if suffix == ".py" else C_STYLE).finditer(source))
    strings = iter(tokens)
    string = next(strings, None)
    external = list(re.finditer(EXTERNAL_FIELDS.get(path, r"(?!)"), source))
    if path == APPLICATION_MANIFEST and not manifest_projections(source):
        yield 0, "productversion", "", "Application manifest projections must read Directory.Build.props"
    for match in DYNAMIC_FIELD.finditer(source):
        start, offset = match.start("field"), match.start("value")
        while string and string.end() <= start:
            string = next(strings, None)
        if string and string.start() < start < string.end() and string.span() != (start - 1, match.end("field") + 1):
            continue
        field, colon = match["field"].lower(), match["operator"] == ":"
        if any(item.start() <= start < item.end() for item in external) or colon and source[start - 1:start] == ".":
            continue
        if path == APPLICATION_MANIFEST and field in ("hostversion", "productversion"):
            continue
        prefix, value = source[source.rfind("\n", 0, start) + 1:start], match["value"].strip()
        if field == "version" and not (re.search(r"\bconst\b", prefix) or colon and re.search(r"""(?:^|[{,])\s*["']?$""", prefix)):
            continue
        if colon and (re.fullmatch(r"(?:string|number|boolean|unknown|any|never)(?:\[\])?", value)
                      or value.startswith("{") and path.endswith(".generated.ts")):
            continue
        literal = re.match(QUOTED + r"|(?:-?\d+(?:\.\d+)*)\b", source[offset:])
        if literal and RHS_END.match(source, offset + literal.end()) or copied_product_version(field, source, offset):
            continue
        yield offset, field, "", re.sub(r"\s+", " ", value)
    starts = {token.start() + token[0].startswith('@"') for token in tokens}
    for match in DOMAIN_JOIN.finditer(source):
        if match.start() not in starts:
            continue
        prefix, following = match["prefix"], source[match.end():]
        formed = DOMAIN_PATTERN.search('"' + prefix + '"')
        literals = JOINED_STRINGS.match(following)
        tail = "".join(value[1:-1] for value in re.findall(QUOTED, literals[0])) if literals else ""
        combined = DOMAIN_PATTERN.search('"' + prefix + tail + '"')
        if formed and (not combined or formed[0] == combined[0]):
            continue
        if combined or re.search(r"[-./_]v$", prefix) or re.match(r"(?i)(?:format|schema|protocol)?version\b", following):
            expression = source[match.start():match.end() + (literals.end() if literals else 0)]
            yield match.start(), "domain", "", re.sub(r"\s+", " ", expression).strip()

FORMAT_MEMBER = re.compile(
    r"""(?<![\w-])(?:""" + RECEIVER + r""")?(?P<quote>["']?)(?:format|kind)(?P=quote)\]?\s*"""
    r"""(?P<op>[:=]|===|==)\s*(?P<value>["'](?:nexus|maa)[.-][\w.-]+["']|\{)""")
SCOPE_TOKEN = re.compile(C_STYLE.pattern + r"|(?P<delimiter>[{}()\[\]])")
BOOLEAN_OPERATOR = re.compile(QUOTED + r"|!==|===|&&|\|\||!(?!=)")

SUBJECT = re.compile(RECEIVER + r"""["']?(?:""" + VERSION_FIELD + ")" + FIELD_END + OPERATOR + r"""["']?$""", re.IGNORECASE)
CONDITION = re.compile(r"\b(?:if|while)\s*$")
SWITCH = re.compile(r"\bswitch\s*\(\s*" + RECEIVER + r"""["']?(?:format|kind)(?:["']\])?\s*\)\s*$""")
CASE = re.compile(r"(?:^\s*|[;}]?\s*;\s*break\s*;\s*)\bcase\s+(?P<format>" + QUOTED
                  + r")\s*:\s*(?:(?:if\s*\(|return\s+)\s*)?$")

def reader_format(condition, receiver):
    operators = {"!==": "!=", "===": "==", "&&": " and ", "||": " or ", "!": " not "}
    normalized = BOOLEAN_OPERATOR.sub(lambda token: operators.get(token[0], token[0]), condition).strip()
    try:
        expression = ast.parse("(" + normalized + ")", mode="eval").body
    except SyntaxError:
        return None
    if any(isinstance(node, ast.Or) for node in ast.walk(expression)):
        return None
    terms = [expression]
    for term in terms:
        if isinstance(term, ast.BoolOp) and isinstance(term.op, ast.And):
            terms.extend(term.values)
    names = {m["value"][1:-1] for term in terms if isinstance(term, ast.Compare)
             and (m := FORMAT_MEMBER.fullmatch(ast.unparse(term))) and m["receiver"] == receiver and m["op"] == "=="}
    return next(iter(names)) if len(names) == 1 else None

def python_conditions(source):
    lines = source.splitlines(keepends=True)
    starts = [0, *(match.end() for match in re.finditer("\n", source))]
    for node in ast.walk(ast.parse(source)):
        if isinstance(node, (ast.If, ast.While)):
            yield (*python_span(node.test, lines, starts), ast.unparse(node.test))
        if isinstance(node, ast.Match):
            for case in node.cases:
                if isinstance(case.pattern, ast.MatchValue):
                    test = case.guard or case.body[0]
                    yield (*python_span(test, lines, starts),
                           f"{ast.unparse(node.subject)} == {ast.unparse(case.pattern.value)}")

def python_span(node, lines, starts):
    return tuple(starts[line - 1] + len(lines[line - 1].encode()[:column].decode())
                 for line, column in ((node.lineno, node.col_offset), (node.end_lineno, node.end_col_offset)))

def receiver_at(source, offset):
    if match := REVERSE_RANGE.match(source, offset):
        return match["receiver"], offset
    start = max(0, offset - 250)
    match = SUBJECT.search(source[start:offset])
    return (match["receiver"], start + match.start()) if match and match["op"] not in (":", "=", ",") else (None, offset)

def format_owners(source, offsets, python):
    identifiers = {}
    for match in FORMAT_MEMBER.finditer(source):
        if match["receiver"] is not None or match["op"] not in (":", "="):
            continue
        value = match["value"]
        found = json_at(source, ("const",), match.start("value")) if value == "{" else (value[1:-1],)
        if found and isinstance(found[0], str):
            identifiers[match.start()] = found[0]
    locations = iter(sorted(identifiers.keys() | offsets))
    schema_objects = {match.end() for match in SCHEMA_PROPERTY.finditer(source)}
    members, enclosing, ends, stack = defaultdict(set), {}, {}, []
    location, previous_end = next(locations, None), 0
    for token in SCOPE_TOKEN.finditer(source):
        while location is not None and location <= token.start():
            if stack and location in identifiers and location >= previous_end:
                members[stack[-1]].add(identifiers[location])
            if location in offsets:
                enclosing[location] = tuple(stack)
            location = next(locations, None)
        delimiter = token["delimiter"]
        if delimiter in ("{", "(", "["):
            stack.append(token.start())
        if delimiter in ("}", ")", "]") and stack and {"}": "{", ")": "(", "]": "["}[delimiter] == source[stack[-1]]:
            ends[stack.pop()] = token.start()
        previous_end = token.end()
    conditions = list(python_conditions(source)) if python else []
    owners = {}
    for offset, scopes in enclosing.items():
        receiver, start = receiver_at(source, offset)
        if receiver:
            owner = predicate_owner(source, offset, receiver, start, scopes, ends, conditions)
        else:
            scope = scopes[-2] if len(scopes) > 1 and scopes[-1] in schema_objects else scopes[-1] if scopes else None
            names = members.get(scope, ())
            owner = next(iter(names)) if len(names) == 1 else None
        owners[offset] = owner
    return owners

def predicate_owner(source, offset, receiver, start, scopes, ends, conditions):
    for lo, hi, condition in conditions:
        if lo <= offset < hi:
            return reader_format(condition, receiver)
    for scope in reversed(scopes):
        header = source[max(0, scope - 200):scope]
        if (source[scope] == "(" and scope in ends and CONDITION.search(header)
                and (owner := reader_format(source[scope + 1:ends[scope]], receiver))):
            return owner
        if source[scope] == "{" and (switch := SWITCH.search(header)) and switch["receiver"] == receiver:
            case = CASE.search(source[scope + 1:start])
            return case["format"][1:-1] if case else None
    return None

def expected_value(policy, field, value, display, owner, reader):
    versions = policy["versions"]
    if field == "route":
        limits = policy["apiOrdinals"]
        prefixes = [prefix for prefix in limits["overrides"]
                    if "${" not in display and (display == prefix or display.startswith(prefix + "/"))]
        return (limits["overrides"][max(prefixes, key=len)] if prefixes else limits["default"],)
    if field == "domain":
        match = DOMAIN_PATTERN.search('"' + value + '"')
        limits = policy["domains"]
        return (limits["overrides"].get(match["base"], limits["defaultOrdinal"]),)
    if field == "sdkassembly":
        return (versions["sdk"].split("-", 1)[0] + ".0",)
    key = PRODUCT_VERSION_KEYS.get(field)
    if field == "ownpackageversion":
        key = "package" if "package" in versions else "product"
    if key == "product" and key not in versions:
        key = "minHost"
    if key in versions:
        return (versions[key],)
    limits = policy["formats"]
    override = limits["overrides"].get(owner)
    if override is None:
        return (limits["default"],)
    return (override["current"], *override["legacyReadable"]) if reader else (override["current"],)

def observed_ordinals(field, value):
    if field != "domain":
        return (value,)
    domain = DOMAIN_PATTERN.search('"' + value + '"')
    return tuple(domain[key] for key in ("ordinal", "entropy", "tail") if domain[key] is not None)

def scan(policy, paths, read, *, covered=()):
    errors = []
    for path in sorted(paths):
        name = PurePosixPath(path)
        if path in PROTECTED or "tests" in name.parts or name.suffix not in SOURCE_SUFFIXES:
            continue
        if (data := read(path)) is None:
            continue
        source = code_source(path, data.decode("utf-8"))
        found = sorted({*markers(path, source), *dynamic_markers(path, source)})
        overrides = policy["formats"]["overrides"]
        offsets = {offset for offset, field, value, _ in found
                   if value and not field.startswith("positional:") and field not in ("route", "domain")}
        owners = format_owners(source, offsets, name.suffix == ".py") if overrides and offsets else {}
        reported = set()
        for offset, field, value, display in found:
            line = source.count("\n", 0, offset) + 1
            if (path, offset, display) in covered:
                continue
            if not value:
                code, expected = "VERSION_OWNER_UNKNOWN", ()
            else:
                field, _, role = field.partition(":")
                owner = role if field == "positional" else owners.get(offset)
                prefix = source[max(0, offset - 100):offset]
                reader = role == "read" or bool(re.search(r"""(?:!==|===|!=|==|\bis(?:\s+not)?)\s*["']?$""", prefix))
                expected = expected_value(policy, field, value, display, owner, reader)
                if (role in ORDERED and field not in PRODUCT_VERSION_KEYS and value.isdecimal()
                        and {"operator": role, "value": int(value)} in overrides.get(owner, {}).get("orderedReaders", ())):
                    continue
                if role in ORDERED:
                    display = f"{field} {role} {value}"
                elif set(observed_ordinals(field, value)) <= set(map(str, expected)):
                    continue
                code = "VERSION_CHANGE_REQUIRES_APPROVAL"
            if (code, line, display) not in reported:
                reported.add((code, line, display))
                old = expected[0] if len(expected) == 1 else list(expected) or None
                errors.append(diagnostic(policy, code, path, line, old=old, new=display, affected=[field, path]))
    return errors

def unique_object(pairs):
    result = dict(pairs)
    if len(result) != len(pairs):
        raise ValueError("Duplicate JSON key")
    return result

def positive_integer(value):
    return type(value) is int and value > 0

SEMVER = r"\d+\.\d+\.\d+(?:-[\w.-]+)?"
VERSION_TYPES = dict.fromkeys(("product", "sdk", "package", "minHost"), SEMVER)
VERSION_TYPES.update(assembly=r"\d+\.\d+\.\d+\.\d+", installationGeneration=r"v[1-9]\d*")

def read_policy(data):
    policy = json.loads(data, object_pairs_hook=unique_object)
    required = {"repository", "cycle", "versions", "anchors", "formats", "domains", "apiOrdinals"}
    if policy.keys() - {"extensionManifests"} != required:
        raise ValueError("Invalid version policy fields")
    if any(not isinstance(policy[key], str) or not policy[key].strip() for key in ("repository", "cycle")):
        raise ValueError("Invalid version policy identity")
    versions, anchors = policy["versions"], policy["anchors"]
    if not versions or not isinstance(anchors, list) or not anchors:
        raise ValueError("The version policy requires versions and anchors")
    if any(not (re.fullmatch(VERSION_TYPES[key], value) if key in VERSION_TYPES
                else key in ("uiAbi", "storageUserVersion") and positive_integer(value))
           for key, value in versions.items()):
        raise ValueError("Invalid locked version")
    for anchor in anchors:
        path = PurePosixPath(anchor["path"])
        if (len(set(ANCHOR_KINDS) & anchor.keys()) != 1 or anchor["version"] not in versions
                or path.is_absolute() or ".." in path.parts):
            raise ValueError("Invalid version anchor: " + str(path))
    for key, default in (("formats", "default"), ("domains", "defaultOrdinal"), ("apiOrdinals", "default")):
        limits = policy[key]
        if not positive_integer(limits[default]):
            raise ValueError("Invalid ordinal policy: " + key)
        if any(not name or not (valid_format_rule(override) if key == "formats" else
                                positive_integer(override) and (key != "apiOrdinals" or ROUTE.fullmatch(name)))
               for name, override in limits["overrides"].items()):
            raise ValueError("Invalid ordinal override: " + key)
    return policy

def valid_format_rule(rule):
    legacy, ranges = rule["legacyReadable"], rule.get("orderedReaders", [])
    return (isinstance(legacy, list) and isinstance(ranges, list)
            and all(positive_integer(n) for n in (rule["current"], *legacy))
            and all(set(item) == {"operator", "value"} and item["operator"] in ORDERED and positive_integer(item["value"])
                    for item in ranges))

def check_view(policy, paths, read, scan_paths):
    errors, covered = declaration_errors(policy, read)
    actual = {path for path in paths if EXTENSION_PATH.fullmatch(path)}
    declared = set(policy.get("extensionManifests", actual))
    for path in sorted(declared ^ actual):
        code = "VERSION_DECLARATION_MISSING" if path in declared else "VERSION_OWNER_UNKNOWN"
        errors.append(diagnostic(policy, code, path))
    return errors + scan(policy, scan_paths, read, covered=covered)

def commit(view, value):
    if not value or not re.fullmatch(r"[a-fA-F0-9]{40}|[a-fA-F0-9]{64}", value):
        return None
    result = view.git("rev-parse", "--verify", value + "^{commit}", optional=True)
    return result.decode("ascii").strip() if result else None

def approved(root, record_path, repository, base, changes, *, head, target, bootstrap, pr_changes):
    if record_path is None:
        return False
    try:
        if (record_path := Path(record_path).resolve()).is_relative_to(root.resolve()):
            return False
        record = json.loads(record_path.read_bytes(), object_pairs_hook=unique_object)
        if record["repository"] != repository:
            return False
        if "baseCommit" in record or "files" in record:
            return (not bootstrap and set(record) == {"repository", "baseCommit", "files"}
                    and record["baseCommit"] == base and all(data is not None for data in changes.values())
                    and record["files"] == {path: sha256(data).hexdigest() for path, data in changes.items()}
                    and all(changes[path] == data for path, data in pr_changes))
        # The CI workflow already supplies immutable Git identities for both input trees.
        return (head is not None and record["base"] == base and record["head"] == head
                and record["target"] == target and type(record["paths"]) is list
                and len(record["paths"]) == len(changes) and set(record["paths"]) == changes.keys()
                and record.get("bootstrap", False) is bootstrap
                and bool(record["approver"].strip()) and bool(record["reason"].strip()))
    except (OSError, ValueError, KeyError, TypeError, AttributeError, RuntimeError):
        return False

def protected_changes(base, view):
    return {path: content for path in PROTECTED if (content := view.read(path)) != base.read(path)}

def inspect_ci(root, base, head, target, approval, identity):
    disk = GitView(root)
    base, head = commit(disk, base), commit(disk, head)
    if not base or not head:
        return [diagnostic(identity, "VERSION_BASE_UNAVAILABLE", POLICY, new="Missing CI commit")]
    baseline_view = GitView(root, base)
    bootstrap = baseline_view.read(ENGINE) is None
    ancestor = disk.git("merge-base", base, head, optional=True)
    baseline = baseline_view.read(POLICY)
    if not ancestor or not (baseline or bootstrap):
        return [diagnostic(identity, "VERSION_BASE_UNAVAILABLE", POLICY, old=base)]
    policy = identity if bootstrap else json.loads(baseline)
    ancestor = ancestor.decode("ascii").strip()
    if target is not None:
        target = commit(disk, target)
        parents = disk.git("show", "-s", "--format=%P", target).decode("ascii").split() if target else None
        if not target or (target == head and ancestor != base) or (target != head and parents != [base, head]):
            return [diagnostic(policy, "VERSION_BASE_UNAVAILABLE", POLICY, old=[base, head], new=parents)]
    else:
        tree = disk.git("merge-tree", "--write-tree", base, head, optional=True) if ancestor != base else None
        target = head if ancestor == base else tree.decode("ascii").splitlines()[0] if tree else None
        if not target:
            return [diagnostic(policy, "VERSION_BASE_UNAVAILABLE", POLICY, new="No conflict-free CI merge tree")]
    target_view, pr_view = GitView(root, target), GitView(root, head)
    ancestor_view = GitView(root, ancestor)
    pr_changes = protected_changes(ancestor_view, pr_view)
    target_changes = pr_changes if target == head else protected_changes(baseline_view, target_view)
    changed = {**pr_changes, **target_changes}
    candidate = target_view.read(POLICY)
    if bootstrap:
        if not (engine := target_view.read(ENGINE)) or engine != pr_view.read(ENGINE) or candidate != pr_view.read(POLICY):
            return [diagnostic(identity, "VERSION_BASE_UNAVAILABLE", POLICY, old=base)]
        policy = read_policy(candidate)
    full = changed or bootstrap
    if full and not approved(root, approval, policy["repository"], base, changed, head=head, target=target,
                             bootstrap=bootstrap, pr_changes=pr_changes.items()):
        if bootstrap:
            return [diagnostic(policy, "VERSION_BASE_UNAVAILABLE", POLICY, old=base)]
        return [diagnostic(policy, "VERSION_POLICY_CHANGED", path, old=base, new=target) for path in sorted(changed)]
    candidate_policy = policy if bootstrap else read_policy(candidate)
    if candidate_policy["repository"] != policy["repository"]:
        raise ValueError("The version policy repository cannot change")
    policy = candidate_policy
    paths = target_view.paths()
    errors = check_view(policy, paths, target_view.read, paths if full else target_view.changes(base, paths))
    if target != head:
        paths = pr_view.paths()
        scanned = paths if full else pr_view.changes(ancestor, paths | ancestor_view.paths())
        reported = {(error["code"], error["path"], error["new"]) for error in errors}
        errors.extend(error for error in check_view(policy, paths, pr_view.read, scanned)
                      if (error["code"], error["path"], error["new"]) not in reported
                      and (full or error["path"] in scanned))
    return errors

def inspect(root, *, mode="working-tree", base=None, head=None, target=None, approval=None, frozen=None, full=False):
    root = Path(root)
    identity = {"repository": root.name, "cycle": "0.18.0-unreleased"}
    try:
        if mode == "ci":
            return inspect_ci(root, base, head, target, approval, identity)
        view = GitView(root, ":" if mode == "staged" else None)
        if frozen is not None:
            paths = set(frozen)
            return check_view(read_policy(view.read(POLICY)), paths, view.read, paths)
        if not (baseline := view.git("rev-parse", "--verify", "HEAD", optional=True)):
            return [diagnostic(identity, "VERSION_BASE_UNAVAILABLE", POLICY, new="Missing HEAD")]
        prior = GitView(root, baseline.decode("ascii").strip())
        if (trusted := prior.read(POLICY)) is None:
            return [diagnostic(identity, "VERSION_BASE_UNAVAILABLE", POLICY, old=prior.revision)]
        identity = json.loads(trusted)
        if changed := protected_changes(prior, view):
            return [diagnostic(identity, "VERSION_POLICY_CHANGED", path, old=prior.revision, new=mode) for path in changed]
        paths = view.paths()
        return check_view(read_policy(trusted), paths, view.read, paths if full else view.changes(prior.revision, paths))
    except (OSError, ValueError, KeyError, TypeError, AttributeError, SyntaxError, re.error) as error:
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
    print(json.dumps(errors, ensure_ascii=False) if as_json or errors else "version guard: PASS", flush=True)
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
