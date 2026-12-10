"""Generate C#/TS message shapes from the authoritative JSON Schemas."""
import argparse
import json
from pathlib import Path
import re
from copy import deepcopy
import hashlib
from urllib.parse import urldefrag, urljoin
from source_lint import check_text, source_names
from version_guard import emit as emit_versions, inspect as inspect_versions


ROOT = Path(__file__).resolve().parent.parent
SDK_NAMESPACE = "NexusPipeline.Extensibility.Protocol"
HOST_NAMESPACE = "NexusPipeline.Platform.Serialization.Protocol"
PROTOCOL_DIRECTORIES = {
    SDK_NAMESPACE: "sdk/dotnet/Protocol",
    HOST_NAMESPACE: "src/platform/Serialization/Protocol",
}


HOST_TYPE_ROOTS = {
    "AutomationBindingPolicyDependency", "AutomationBindingPolicyOverrides", "AutomationBindingSource",
    "AutomationBundle", "AutomationPathsAttachment", "AutomationPathsPortablePath", "AutomationPathsRoot",
    "AutomationRelationsBinding", "AutomationRelationsHook", "AutomationRelationsQueue",
    "AutomationRelationsSchedule", "AutomationRelationsUser", "AutomationScriptAdapterResource",
    "AutomationScriptScript", "AutomationTarget", "ConfigurationSelectorAccess", "ConfigurationSelectorGrant",
    "DetachedSignature", "EmulatorCatalogCandidate", "EmulatorCatalogGroup", "EmulatorCatalogIdentification",
    "EmulatorCatalogInstance", "ExecutionValuesPlanReference", "SecretStatus", "StoreCatalog", "StorePointer",
    "UpdateFeed", "UpdatePayloadManifest", "UpdatePayloadManifestDesktop", "UpdateRecipe", "UpdateRecipeFile",
}


def contract_error(reason, repair="修正 contracts/ 中报错的权威输入，保持引用在仓内并对齐公开契约。"):
    return ValueError(
        f"{reason}\n"
        f"  原因: {reason}\n"
        "  禁止绕过: 不得手改 *.g.cs / *.generated.ts、生成的指纹或 SDK 镜像，也不得跳过契约检查。\n"
        f"  替代方案: {repair} 如有 SDK 导出变更，在 contracts/sdk-exports.json 分类登记，再运行 "
        "python -B tooling/contract_codegen.py 重新生成。\n"
        "  复验命令: python -B tooling/nexus.py check --scope contracts"
    )



def pascal(value):
    return "".join(part[:1].upper() + part[1:] for part in re.split(r"[^A-Za-z0-9]+", value))


class ProtocolGenerator:
    def __init__(self, schemas, root_documents):
        self.schemas = schemas
        self.root_documents = frozenset(schemas if root_documents is None else root_documents)
        self.definitions = {}
        self.typescript = {}

    def resolve(self, reference, current):
        filename, _, pointer = reference.partition("#")
        document = filename or current
        schema = self.schemas[document]
        segments = pointer.strip("/").split("/") if pointer else []
        for segment in segments:
            schema = schema[segment.replace("~1", "/").replace("~0", "~")]
        name = pascal(document.removesuffix(".schema.json"))
        if segments:
            name += pascal(segments[-1])
        return schema, document, name

    def types(self, schema, document, name):
        if not isinstance(schema, dict):
            return "JsonElement", "unknown"
        if "$ref" in schema:
            resolved, doc, resolved_name = self.resolve(schema["$ref"], document)
            return self.types(resolved, doc, resolved_name)
        if "enum" in schema and all(isinstance(v, str) for v in schema["enum"]):
            return "string", " | ".join(json.dumps(v) for v in schema["enum"])
        if "const" in schema:
            constant = schema["const"]
            return ("string" if isinstance(constant, str) else "long"), json.dumps(constant)
        kind = schema.get("type")
        if isinstance(kind, list):
            non_null = [value for value in kind if value != "null"]
            if "null" in kind and len(non_null) == 1:
                cs, ts = self.types(schema | {"type": non_null[0]}, document, name)
                return cs + "?", ts + " | null"
            return "JsonElement", "unknown"
        if kind == "object" and "properties" in schema:
            self.define(name, schema, document)
            return name, name
        if kind == "object":
            return "IReadOnlyDictionary<string, JsonElement>", "Readonly<Record<string, unknown>>"
        if kind == "array":
            cs, ts = self.types(schema.get("items", {}), document, name + "Item")
            return f"IReadOnlyList<{cs}>", f"ReadonlyArray<{ts}>"
        return {
            "string": ("string", "string"), "integer": ("long", "number"),
            "number": ("double", "number"), "boolean": ("bool", "boolean"),
        }.get(kind, ("JsonElement", "unknown"))

    def define(self, name, schema, document):
        if name in self.definitions:
            return
        self.definitions[name] = None
        required = set(schema.get("required", []))
        cs = [f'/// <summary>Wire shape from {document}; validate the schema before use.</summary>',
              "[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]",
              f"public sealed record {name}", "{"]
        ts = [f"export interface {name} {{"]
        for key, value in schema["properties"].items():
            cs_type, ts_type = self.types(value, document, name + pascal(key))
            is_required = key in required
            cs.append(f'    /// <summary>Schema field <c>{key}</c>; constraints are owned by {document}.</summary>')
            cs.append(f'    [JsonPropertyName("{key}")]')
            if not is_required:
                cs.append("    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]")
            modifier = "required " if is_required else ""
            nullable = "" if is_required or cs_type.endswith("?") else "?"
            cs.append(f"    public {modifier}{cs_type}{nullable} {pascal(key)} {{ get; init; }}")
            ts.append(f"  readonly {key}{'' if is_required else '?'}: {ts_type};")
        cs.append("}")
        ts.append("}")
        self.definitions[name] = (document, "\n".join(cs))
        self.typescript[name] = "\n".join(ts)

    def generate(self, namespace, excluded, roots=None):
        for document, schema in sorted(self.schemas.items()):
            if document in self.root_documents and "properties" in schema:
                self.define(pascal(document.removesuffix(".schema.json")), schema, document)
            for key, value in schema.get("$defs", {}).items():
                self.types(value, document, pascal(document.removesuffix(".schema.json")) + pascal(key))
        needed = set(self.definitions) if roots is None else self.definition_closure(roots)
        outputs = {}
        header = "// <auto-generated from contracts/schemas by tooling/contract_codegen.py />\n"
        directory = PROTOCOL_DIRECTORIES[namespace]
        families = {}
        for name, (document, body) in sorted(self.definitions.items()):
            if name in needed and name not in excluded:
                if namespace == HOST_NAMESPACE:
                    body = "\n".join(line for line in body.splitlines() if not line.lstrip().startswith("///"))
                families.setdefault(document, []).append((name, body))
        preamble = header + "#nullable enable\nusing System.Text.Json;\nusing System.Text.Json.Serialization;\n"
        if namespace == HOST_NAMESPACE:
            preamble += f"using {SDK_NAMESPACE};\n"
        preamble += f"\nnamespace {namespace};\n\n"
        for owner, declarations in families.items():
            name = declarations[0][0] if len(declarations) == 1 else pascal(owner.removesuffix(".schema.json")) + "Models"
            relative = f"{directory}/{name}.g.cs"
            if relative in outputs:
                raise contract_error("Duplicate generated protocol output: " + relative)
            outputs[relative] = preamble + "\n\n".join(body for _, body in declarations) + "\n"
        if namespace == SDK_NAMESPACE:
            outputs["sdk/frontend/src/protocol.generated.ts"] = header + "\n\n".join(
                body for _, body in sorted(self.typescript.items())) + "\n"
        return outputs


    def definition_closure(self, roots):
        pending, seen = list(roots), set()
        while pending:
            name = pending.pop()
            if name in seen:
                continue
            seen.add(name)
            _, definition = self.definitions[name]
            properties = re.findall(r"^    public (?:required )?([\w<>?, ]+) \w+ \{", definition, re.MULTILINE)
            pending.extend(self.definitions.keys() & set(re.findall(r"\w+", " ".join(properties))) - seen)
        return seen


def browser_login_limits(root):
    source = (root / "src/core/Desktop/BrowserLoginPolicy.cs").read_text(encoding="utf-8")
    values = dict(re.findall(r"internal const int (Maximum\w+) = (\d+);", source))
    names = ("MaximumValueLength", "MaximumTotalLength", "MaximumValues", "MaximumJsonDepth")
    if set(values) != set(names):
        raise contract_error("Browser login limit declarations differ")
    return ("// Generated by tooling/contract_codegen.py from Core BrowserValueRules.\n'use strict';\n" +
            "module.exports = Object.freeze({\n" + ",\n".join("  " + name + ": " + values[name] for name in names) + "\n});\n")


def load_schemas(root):
    return {path.name: json.loads(path.read_text(encoding="utf-8"))
            for path in sorted((root / "contracts/schemas").glob("*.schema.json"))}


def protocol_outputs(schemas, public):
    outputs = public.generate(namespace=SDK_NAMESPACE, excluded=frozenset())
    internal = ProtocolGenerator(schemas, root_documents=None)
    outputs.update(internal.generate(HOST_NAMESPACE, set(public.definitions), HOST_TYPE_ROOTS))
    return outputs


def public_contract_files(root):
    """Build the in-memory public SDK contract closure for NuGet packaging."""
    schemas = load_schemas(root)
    exports = load_exports(root, schemas)
    selected = public_schemas(schemas, exports)
    catalog, shared = load_ui_abi(root)
    ui = {"ui-elements.json": catalog, "ui-types.json": shared}
    fingerprint, _ = compatibility(root, selected, ui)
    files = {}
    for name, schema in selected.items():
        files["schemas/" + name] = (json.dumps(schema, ensure_ascii=False, indent=2) + "\n").encode("utf-8")
    for name, value in ui.items():
        files[name] = (json.dumps(value, ensure_ascii=False, indent=2) + "\n").encode("utf-8")
    files["fingerprint.json"] = (json.dumps({
        "algorithm": "nexus-sdk-public-semantic-sha256-v1", "sdkVersion": "0.1.0",
        "contractFingerprint": fingerprint, "publicSchemaNames": sorted(selected),
    }, ensure_ascii=False, indent=2) + "\n").encode("utf-8")
    for name in ("sdk-public-api.json", "sdk-frontend-api.json"):
        files[name] = (root / "contracts" / name).read_bytes()
    return files


def expected_outputs(root, shapes_only):
    schemas = load_schemas(root)
    exports = load_exports(root, schemas)
    selected = public_schemas(schemas, exports)
    public = ProtocolGenerator(selected, exports["pluginRoots"])
    outputs = protocol_outputs(schemas, public)
    outputs.update(web_outputs(root, schemas, ProtocolGenerator, SDK_NAMESPACE, public.typescript))
    outputs.update(ui_outputs(root))
    outputs["apps/desktop/browser-login-limits.generated.cjs"] = browser_login_limits(root)
    if shapes_only:
        return outputs
    catalog, shared = load_ui_abi(root)
    ui = {"ui-elements.json": catalog, "ui-types.json": shared}
    fingerprint, _ = compatibility(root, selected, ui)
    outputs["contracts/fingerprint.json"] = json.dumps({
        "algorithm": "nexus-sdk-public-semantic-sha256-v1", "sdkVersion": "0.1.0",
        "contractFingerprint": fingerprint, "publicSchemaNames": sorted(selected),
    }, ensure_ascii=False, indent=2) + "\n"
    outputs["sdk/dotnet/Protocol/SdkIdentity.g.cs"] = (
        '// <auto-generated from contracts by tooling/contract_codegen.py />\n'
        'namespace NexusPipeline.Extensibility;\n\n'
        '/// <summary>Identity of the public plugin contracts and compiled API surface.</summary>\n'
        'public static class SdkIdentity\n{\n'
        '    /// <summary>SDK package version, independent of Host and format versions.</summary>\n'
        '    public const string Version = "0.1.0";\n'
        '    /// <summary>SHA256 of the public semantic schema and compiled API description.</summary>\n'
        f'    public const string ContractFingerprint = "{fingerprint}";\n}}\n')
    outputs["sdk/frontend/src/sdk-identity.generated.ts"] = (
        '// <auto-generated from contracts by tooling/contract_codegen.py />\n'
        'export const sdkVersion = "0.1.0" as const;\n'
        f'export const contractFingerprint = "{fingerprint}" as const;\n')
    return outputs


def reject_unexpected_shapes(root, outputs, shapes_only):
    sdk_identity = root / PROTOCOL_DIRECTORIES[SDK_NAMESPACE] / "SdkIdentity.g.cs"
    unexpected = sorted(path for directory in PROTOCOL_DIRECTORIES.values()
                        for path in (root / directory).glob("*.g.cs")
                        if path.relative_to(root).as_posix() not in outputs
                        and not (shapes_only and path == sdk_identity))
    if unexpected:
        raise contract_error("Unexpected generated protocol source: " + unexpected[0].relative_to(root).as_posix())


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true")
    parser.add_argument("--shapes-only", action="store_true",
                        help="Prepare shapes for the first actual API-descriptor build; not a full compatibility check")
    args = parser.parse_args()
    if args.check and args.shapes_only:
        raise contract_error("Check cannot mutate or omit compatibility evidence", "单独传入 --check 执行完整检查，生成时单独运行 --shapes-only 或省略该选项。")
    outputs = expected_outputs(ROOT, args.shapes_only)
    reject_unexpected_shapes(ROOT, outputs, args.shapes_only)
    mismatches = []
    for relative, text in outputs.items():
        path = ROOT / relative
        data = text.encode("utf-8")
        if path.exists() and path.read_bytes() == data:
            continue
        if args.check:
            mismatches.append(relative)
        else:
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(data)
    if mismatches:
        raise contract_error(f"Generated protocol shapes differ: {mismatches}")
    print(f"{'Checked' if args.check else 'Generated'} {len(outputs)} protocol source files")


NAME = re.compile(r"^[a-z0-9-]+\.schema\.json$")


def load_exports(root, schemas):
    value = json.loads((root / "contracts/sdk-exports.json").read_bytes())
    if set(value) != {"format", "version", "pluginRoots", "controlRoots", "internalRoots", "sharedDocuments", "sharedFragments"} or \
            value["format"] != "nexus.sdk.exports" or value["version"] != 1:
        raise contract_error("Unknown SDK export definition")
    groups = [value[key] for key in ("pluginRoots", "controlRoots", "internalRoots", "sharedDocuments")]
    listed = [name for group in groups for name in group]
    if any(not NAME.fullmatch(name) for name in listed) or len(set(listed)) != len(listed) or set(listed) != set(schemas):
        raise contract_error("Every authoritative schema needs exactly one reviewed export classification")
    fragments = value["sharedFragments"]
    if len(set(fragments)) != len(fragments):
        raise contract_error("Repeated SDK dependency")
    for reference in fragments:
        resolve(schemas, reference, current=None)
    return value


def resolve(schemas, reference, current):
    name, _, fragment = reference.partition("#")
    name = name or current
    if name is None or not NAME.fullmatch(name) or name not in schemas:
        raise contract_error("SDK reference is not an offline authoritative schema")
    parts = fragment.split("/") if fragment else []
    if parts and (len(parts) != 3 or parts[0] != "" or parts[1] not in ("$defs", "properties") or not parts[2]):
        raise contract_error("Only reviewed top-level definition or property references are exported")
    node = schemas[name] if not parts else schemas[name][parts[1]][parts[2].replace("~1", "/").replace("~0", "~")]
    return name, fragment, node


def without_definitions(node):
    if isinstance(node, list):
        return [without_definitions(item) for item in node]
    if isinstance(node, dict):
        return {key: deepcopy(value) if key in ("const", "enum", "default", "examples") else without_definitions(value)
                for key, value in node.items() if key != "$defs"}
    return node


def public_schemas(schemas, exports):
    roots = set(exports["pluginRoots"])
    allowed = set(exports["sharedFragments"])
    pending = [(name, "") for name in sorted(roots)]
    visited, result = set(), {}
    while pending:
        name, fragment = pending.pop()
        if (name, fragment) in visited:
            continue
        visited.add((name, fragment))
        if len(visited) > 256:
            raise contract_error("SDK public reference closure exceeds its fixed limit")
        _, _, original = resolve(schemas, name + ("#" + fragment if fragment else ""), current=None)
        node = without_definitions(deepcopy(original))
        target = result.setdefault(name, {key: schemas[name][key] for key in ("$schema", "$id") if key in schemas[name]})
        if fragment:
            if name not in roots and (name, "") not in visited:
                target["not"] = {}
            key = fragment.split("/")[-1].replace("~1", "/").replace("~0", "~")
            target.setdefault(fragment.split("/")[1], {})[key] = node
        else:
            target.pop("not", None)
            target.update(node)

        def inspect(value):
            if isinstance(value, dict):
                if any(key in value for key in ("$dynamicRef", "$recursiveRef", "$anchor", "$dynamicAnchor")):
                    raise contract_error("Unreviewed dynamic SDK schema reference")
                if "$ref" in value:
                    doc, part, _ = resolve(schemas, value["$ref"], name)
                    reference = doc + ("#" + part if part else "")
                    if doc in exports["internalRoots"]:
                        raise contract_error("SDK reference reaches an internal schema: " + reference)
                    if doc not in roots and reference not in allowed:
                        raise contract_error("SDK reference exceeds its reviewed export closure: " + reference)
                    pending.append((doc, part))
                for key, child in value.items():
                    if key not in ("const", "enum", "default", "examples"):
                        inspect(child)
            elif isinstance(value, list):
                for child in value:
                    inspect(child)
        inspect(node)
    return dict(sorted(result.items()))


def schema_semantics(node):
    if isinstance(node, list):
        return [schema_semantics(item) for item in node]
    if not isinstance(node, dict):
        return node
    result = {}
    for key, value in node.items():
        if key in ("$comment", "description", "title", "examples"):
            continue
        if key in ("properties", "$defs", "patternProperties", "dependentSchemas"):
            result[key] = {name: schema_semantics(child) for name, child in value.items()}
        elif key in ("const", "enum", "default"):
            result[key] = value
        else:
            result[key] = schema_semantics(value)
    return result


def schema_closure(schemas, references):
    pending = list(references)
    visited, result = set(), {}
    while pending:
        reference = pending.pop()
        name, fragment, original = resolve(schemas, reference, current=None)
        identity = (name, fragment)
        if identity in visited:
            continue
        visited.add(identity)
        if len(visited) > 4096:
            raise contract_error("Web schema closure exceeds its supported size")
        node = without_definitions(deepcopy(original))
        target = result.setdefault(name, {key: schemas[name][key] for key in ("$schema", "$id") if key in schemas[name]})
        if fragment:
            group, key = fragment.strip('/').split('/')
            target.setdefault(group, {})[key.replace('~1', '/').replace('~0', '~')] = node
        else:
            target.update(node)

        def inspect(value):
            if isinstance(value, dict):
                if any(key in value for key in ("$dynamicRef", "$recursiveRef", "$anchor", "$dynamicAnchor")):
                    raise contract_error("Web schemas require explicit offline references")
                if "$ref" in value:
                    document, part, _ = resolve(schemas, value["$ref"], name)
                    pending.append(document + ("#" + part if part else ""))
                for key, child in value.items():
                    if key not in ("const", "enum", "default", "examples"):
                        inspect(child)
            elif isinstance(value, list):
                for child in value:
                    inspect(child)
        inspect(node)
    return dict(sorted(result.items()))


def web_outputs(root, schemas, generator, namespace, shared_types=None):
    roots = json.loads((root / "contracts/web-roots.json").read_bytes())
    if set(roots) != {"format", "version", "types"} or \
            roots["format"] != "nexus.web.schema-roots" or roots["version"] != 1:
        raise contract_error("Unknown browser schema roots")
    types = roots["types"]
    if not isinstance(types, list) or not types or len(set(types)) != len(types) or any("#" in name for name in types):
        raise contract_error("Browser wire roots must be unique complete message shapes")
    selected = schema_closure(schemas, types)
    protocol = generator(selected, types)
    protocol.generate(namespace=namespace, excluded=frozenset())
    header = "// <auto-generated from contracts/schemas by tooling/contract_codegen.py />\n"
    shared_types = shared_types or {}
    shared = [name for name, body in sorted(protocol.typescript.items()) if shared_types.get(name) == body]
    if shared:
        header += "import type {\n  " + ",\n  ".join(shared) + "\n} from '@nexuspipeline/extension-sdk';\n"
        header += "export type { " + ", ".join(shared) + " };\n\n"
    return {
        "apps/web/src/control/wire.generated.ts": header +
            "\n\n".join(body for name, body in sorted(protocol.typescript.items()) if name not in shared) + "\n",
    }


def canonical(value):
    return (json.dumps(value, ensure_ascii=False, sort_keys=True, separators=(",", ":")) + "\n").encode()


def digest(value):
    return hashlib.sha256(canonical(value)).hexdigest()


def api_descriptor(root, name, expected):
    value = json.loads((root / "contracts" / name).read_bytes())
    if set(value) != {"format", "version", "assembly", "declarations"} or \
            value["format"] != expected or value["version"] != 1 or not value["declarations"]:
        raise contract_error("Invalid public API descriptor", "修正 SDK 源码后运行 python -B tooling/sdk_refresh.py --output D:/Projects/Temp/nexus-sdk-refresh 刷新描述符。")
    return value


def compatibility(root, schemas, ui):
    dotnet = api_descriptor(root, "sdk-public-api.json", "nexus.sdk.dotnet-public-api")
    frontend = api_descriptor(root, "sdk-frontend-api.json", "nexus.sdk.frontend-public-api")
    value = {"schemas": {name: schema_semantics(schema) for name, schema in schemas.items()},
             "ui": ui, "dotnetApi": dotnet, "frontendApi": frontend}
    return digest(value), value


def load_ui_abi(root):
    catalog = json.loads((root / "contracts/ui-elements.json").read_bytes())
    shared = json.loads((root / "contracts/ui-types.json").read_bytes())
    if set(catalog) != {"abiVersion", "eventPolicy", "elements"} or catalog["abiVersion"] != 1 or not isinstance(catalog["elements"], dict):
        raise contract_error("UI catalog does not match the canonical ABI structure")
    for name, value in catalog["elements"].items():
        if not re.fullmatch(r"nexus-[a-z]+(?:-[a-z]+)*", name):
            raise contract_error("Unknown UI name: " + name)
        if set(value) != {"properties", "defaults", "slots", "events"}:
            raise contract_error("UI element contains unexpected or missing ABI fields: " + name)
        if set(value["properties"]) != set(value["defaults"]):
            raise contract_error("Every public UI property needs an explicit default: " + name)
    if len(catalog["elements"]) != 40:
        raise contract_error("Public UI registry must contain the forty retained elements")
    return catalog, shared


def ui_outputs(root):
    catalog, shared = load_ui_abi(root)
    known = set(shared["aliases"]) | {name.split("<")[0] for name in shared["interfaces"]} | {"T"}

    def kind(text):
        primitives = {"string": "string", "boolean": "boolean", "number": "number", "null": "null", "date": "string", "HTMLElement": "HTMLElement", "File": "File"}
        if text in primitives: return primitives[text]
        if text in known: return text
        if text.startswith("Change<") and text.endswith(">"):
            return "Change<" + kind(text[7:-1]) + ">"
        if text == "HH:mm|string-empty": return "string"
        if text == "{from:date|null,to:date|null}": return "DateRange"
        if text == "readonly(file|folder)[]": return "readonly ('file' | 'folder')[]"
        if "|" in text:
            return " | ".join(kind(part) if part in primitives or part in known or part.endswith("[]") else json.dumps(part) for part in text.split("|"))
        if text.startswith("readonly ") and text.endswith("[]"):
            return "readonly " + kind(text[9:-2]) + "[]"
        if text.endswith("[]"):
            return "readonly " + kind(text[:-2]) + "[]"
        raise contract_error("Unknown public UI property type: " + text)

    def interface(name, fields, readonly):
        prefix = "  readonly " if readonly else "  "
        return "export interface " + name + " {\n" + "\n".join(prefix + key + ": " + kind(value) + ";" for key, value in fields.items()) + "\n}\n"

    lines = ['// <auto-generated from contracts/ui-elements.json and contracts/ui-types.json by tooling/contract_codegen.py />',
             'export const uiAbiVersion = 1 as const;']
    for name, value in shared["aliases"].items(): lines.append("export type " + name + " = " + kind(value) + ";")
    for name, value in shared["interfaces"].items(): lines.append(interface(name, value, readonly=True))
    projections, definitions, events = [], {}, []
    for name, value in catalog["elements"].items():
        projected = "".join(part.title() for part in name.split("-")) + "Properties"
        lines.append(interface(projected, value["properties"], readonly=False))
        projections.append("  " + json.dumps(name) + ": " + projected + ";")
        definitions[name] = {key: value[key] for key in ("properties", "defaults", "slots")}
        details = ["    " + json.dumps(event) + ": " + ("MouseEvent" if detail == "native MouseEvent" else "CustomEvent<" + kind(detail) + ">") + ";"
                   for event, detail in value["events"].items()]
        events.append("  " + json.dumps(name) + ": {\n" + "\n".join(details) + "\n  };")
    lines.append("export interface UiElementProperties {\n" + "\n".join(projections) + "\n}\n")
    lines.append("export type UiElementName = keyof UiElementProperties;\n")
    lines.append("export type UiElement<N extends UiElementName> = HTMLElement & UiElementProperties[N];")
    lines.append("export interface UiElementEvents {\n" + "\n".join(events) + "\n}")
    lines.append("export const uiElementDefinitions = " + json.dumps(definitions, ensure_ascii=False, indent=2) + " as const;")
    return {"sdk/frontend/src/ui-elements.generated.ts": "\n\n".join(lines) + "\n"}


def check_generated(root):
    outputs = expected_outputs(root, shapes_only=False)
    reject_unexpected_shapes(root, outputs, shapes_only=False)
    for name, expected in outputs.items():
        if not (root / name).is_file() or (root / name).read_bytes() != expected.encode('utf-8'):
            raise contract_error('Generated contract output differs: ' + name)
    return len(outputs)


def check_source(root, records=None):
    from web_build import verify_lock
    frozen = None if records is None else [record['path'] for record in records]
    if emit_versions(inspect_versions(root, frozen=frozen)):
        return 1
    verify_lock(root)
    check_generated(root)
    return check_text(root, source_names(root) if frozen is None else frozen)


def no_duplicates(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise contract_error(f"Duplicate contract field: {key}")
        result[key] = value
    return result


def strict_json(path):
    return json.loads(path.read_text(encoding="utf-8"), object_pairs_hook=no_duplicates,
                      parse_constant=lambda value: (_ for _ in ()).throw(contract_error(f"Non-finite JSON in {path}: {value}")))


def check_contracts(root):
    documents = {}
    for path in (root / "contracts").rglob("*.json"):
        value = strict_json(path)
        if path.parent == root / "contracts/schemas":
            identifier = value["$id"]
            if identifier in documents:
                raise contract_error(f"Duplicate schema identity: {path} ({identifier})")
            if value["$schema"] != "https://json-schema.org/draft/2020-12/schema":
                raise contract_error(f"Unexpected schema dialect: {path} ({value['$schema']})")
            documents[identifier] = value

    references = []

    def inspect(value, base):
        if isinstance(value, dict):
            if isinstance(value.get("format"), str) and value["format"] not in ("uuid", "date-time", "uri"):
                raise contract_error("Schema uses an unregistered format")
            if "$ref" in value:
                references.append(urljoin(base, value["$ref"]))
            for child in value.values():
                inspect(child, base)
        elif isinstance(value, list):
            for child in value:
                inspect(child, base)

    for identifier, schema in documents.items():
        inspect(schema, identifier)
    for reference in references:
        identifier, fragment = urldefrag(reference)
        if identifier not in documents:
            raise contract_error(f"Schema reference is not registered offline: {reference}")
        value = documents[identifier]
        for segment in fragment.strip("/").split("/") if fragment else []:
            value = value[segment.replace("~1", "/").replace("~0", "~")]
    output_count = check_generated(root)
    if (root / "contracts/sdk-public").exists():
        raise contract_error("Generated contracts/sdk-public mirror must not be committed to source")
    staged = public_contract_files(root)
    print(f"contracts check: {len(documents)} schemas, {len(references)} offline references, {output_count} generated outputs, {len(staged)} staged SDK files")
    return 0


if __name__ == "__main__":
    main()
