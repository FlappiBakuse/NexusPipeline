"""Check file boundaries and text hygiene without claiming product behavior."""
import json
from urllib.parse import urldefrag, urljoin

from source_lint import check_text, source_names
from contract_codegen import PROTOCOL_DIRECTORIES, expected_outputs, public_contract_files
from version_guard import emit as emit_versions, inspect as inspect_versions


def check_source(root, records=None):
    frozen = None if records is None else [record["path"] for record in records]
    if emit_versions(inspect_versions(root, frozen=frozen)):
        return 1
    registry = json.loads((root / "tooling/generated_sources.json").read_text(encoding="utf-8"))
    generated = expected_outputs(root, shapes_only=False)
    for entry in registry["files"]:
        if entry["path"] == "apps/web/package-lock.json" and entry["generator"] == "npm" and entry["verifyCommand"] == ["python", "-B", "tooling/web_build.py", "--check-lock"]:
            from web_build import verify_lock
            verify_lock(root)
            continue
        if entry["generator"] != "tooling/contract_codegen.py" or entry["verifyCommand"] != ["python", "-B", "tooling/contract_codegen.py", "--check"]:
            raise ValueError("Unrecognized generated source verifier")
        relative = entry["path"]
        if relative not in generated or (root / relative).read_bytes() != generated[relative].encode("utf-8"):
            raise ValueError("Generated source does not match its authoritative generator")
    return check_text(root, source_names(root) if frozen is None else frozen)


def no_duplicates(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"Duplicate contract field: {key}")
        result[key] = value
    return result


def strict_json(path):
    return json.loads(path.read_text(encoding="utf-8"), object_pairs_hook=no_duplicates,
                      parse_constant=lambda _: (_ for _ in ()).throw(ValueError("Non-finite JSON")))


def check_contracts(root):
    documents = {}
    for path in (root / "contracts").rglob("*.json"):
        value = strict_json(path)
        if path.parent == root / "contracts/schemas":
            identifier = value["$id"]
            if identifier in documents:
                raise ValueError("Duplicate schema identity")
            if value["$schema"] != "https://json-schema.org/draft/2020-12/schema":
                raise ValueError("Unexpected schema dialect")
            documents[identifier] = value

    references = []

    def inspect(value, base):
        if isinstance(value, dict):
            if isinstance(value.get("format"), str) and value["format"] not in ("uuid", "date-time", "uri"):
                raise ValueError("Schema uses an unregistered format")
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
            raise ValueError("Schema reference is not registered offline")
        value = documents[identifier]
        for segment in fragment.strip("/").split("/") if fragment else []:
            value = value[segment.replace("~1", "/").replace("~0", "~")]
    outputs = expected_outputs(root, shapes_only=False)
    for relative, expected in outputs.items():
        if (root / relative).read_bytes() != expected.encode("utf-8"):
            raise ValueError(f"Generated contract output differs: {relative}")
    for directory in PROTOCOL_DIRECTORIES.values():
        actual = {path.relative_to(root).as_posix() for path in (root / directory).glob("*.g.cs")}
        expected = {name for name in outputs if name.startswith(directory + "/") and name.endswith(".g.cs")}
        if actual != expected:
            raise ValueError("Generated DTO ownership differs from the reviewed export")
    if (root / "contracts/sdk-public").exists():
        raise ValueError("Generated contracts/sdk-public mirror must not be committed to source")
    staged = public_contract_files(root)
    print(f"contracts check: {len(documents)} schemas, {len(references)} offline references, {len(outputs)} generated outputs, {len(staged)} staged SDK files")
    return 0
