"""Generate C#/TS message shapes from the authoritative JSON Schemas."""
import argparse
import json
from pathlib import Path
import re

ROOT = Path(__file__).resolve().parent.parent
SDK_NAMESPACE = "NexusPipeline.Extensibility.Protocol"
HOST_NAMESPACE = "NexusPipeline.Platform.Serialization.Protocol"
PROTOCOL_DIRECTORIES = {
    SDK_NAMESPACE: "sdk/dotnet/Protocol",
    HOST_NAMESPACE: "src/platform/Serialization/Protocol",
}


HOST_TYPE_ROOTS = {
    "AutomationBindingPolicyDependency", "AutomationBindingPolicyOverrides", "AutomationBindingSource",
    "AutomationBundle", "AutomationPathsAttachment", "AutomationPathsPortablePath",
    "AutomationPathsRoot", "AutomationRelationsBinding", "AutomationRelationsHook",
    "AutomationRelationsQueue", "AutomationRelationsSchedule", "AutomationRelationsUser",
    "AutomationScriptAdapterResource", "AutomationScriptScript", "AutomationTarget",
    "BrowserLoginPolicy", "ConfigurationEditOutput", "ConfigurationEditOutputReference",
    "ConfigurationExchangePlan", "ConfigurationExchangePlanEditPolicyDocumentsItem", "ConfigurationExchangePlanOriginalObjectsItem",
    "ConfigurationExchangePlanPhysicalClaimsItem", "ConfigurationRunState", "ConfigurationRunStateTasksItem",
    "ConfigurationRunStateTasksItemInitialValuesItem", "ConfigurationRunStateTasksItemRepetitionsItem", "ConfigurationSelectorAccess",
    "ConfigurationSelectorGrant", "ConfigurationWorkspace", "ConfigurationWorkspaceCandidateObjectsItem",
    "ControlAdapterCommand", "ControlAdapterCommandSelection", "ControlAutomationChange",
    "ControlAutomationReorder", "ControlConfigurationImport", "ControlConfigurationValue",
    "ControlEmulatorDiscover", "ControlExecutionCancellation", "ControlExtensionApply",
    "ControlExtensionReconcile", "ControlHostSettings", "ControlInterfaceChange",
    "ControlMaintenancePrepare", "ControlNativeEditor", "ControlNotificationCommandInput",
    "ControlProjectSurface", "ControlScriptSource", "ControlServiceSettings",
    "DesktopChannel", "DesktopSession", "DetachedSignature",
    "EmulatorCatalogCandidate", "EmulatorCatalogGroup", "EmulatorCatalogIdentification",
    "EmulatorCatalogInstance", "EmulatorTargetCommand", "EmulatorTargetFrozen",
    "EmulatorTargetSelection", "ExecutionAdapter", "ExecutionAdapterResource",
    "ExecutionAdapterSourceFile", "ExecutionAdapterSourceFileContent", "ExecutionJournal",
    "ExecutionOutcomes", "ExecutionPlan", "ExecutionPlanCaptureRuntime",
    "ExecutionPlanConfigurationSlotsItem", "ExecutionPlanContentReference", "ExecutionPlanExtensionLocksItem",
    "ExecutionPlanHook", "ExecutionPlanJudgementNetwork", "ExecutionPlanJudgementWorker",
    "ExecutionPlanLogTarget", "ExecutionPlanPhysicalClaimsItem", "ExecutionPlanRetryPolicy",
    "ExecutionPlanRootBindingsItem", "ExecutionPlanSelectionItem", "ExecutionPlanSourceRevisionsItem",
    "ExecutionPlanStep", "ExecutionProvider", "ExecutionTarget",
    "ExecutionTargetAndroid", "ExecutionTargetLaunch", "ExecutionValuesPlanReference",
    "FileTree", "FileTreeEntriesItem", "FileTreePhysicalObject",
    "Instance", "RunAttemptPlan", "RunAttemptPlanConfigurationPlansItem",
    "RunAttemptPlanInitialLogsItem", "SecretStatus", "StoreCatalog",
    "StorePointer", "UpdateFeed", "UpdatePayloadManifest",
    "UpdatePayloadManifestDesktop", "UpdateRecipe", "UpdateRecipeFile",
    "WriterJobClosure", "WriterJobClosureProcess",
}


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
                raise ValueError("Duplicate generated protocol output: " + relative)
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
        raise ValueError("Browser login limit declarations differ")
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
    from schema_exports import load_exports, public_schemas
    from contract_identity import compatibility
    from ui_codegen import load_ui_abi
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
    from schema_exports import load_exports, public_schemas, web_outputs
    from contract_identity import compatibility
    from ui_codegen import load_ui_abi, ui_outputs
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
        raise ValueError("Unexpected generated protocol source: " + unexpected[0].relative_to(root).as_posix())


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true")
    parser.add_argument("--shapes-only", action="store_true",
                        help="Prepare shapes for the first actual API-descriptor build; not a full compatibility check")
    args = parser.parse_args()
    if args.check and args.shapes_only:
        raise ValueError("Check cannot mutate or omit compatibility evidence")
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
        raise ValueError(f"Generated protocol shapes differ: {mismatches}")
    print(f"{'Checked' if args.check else 'Generated'} {len(outputs)} protocol source files")


if __name__ == "__main__":
    main()
