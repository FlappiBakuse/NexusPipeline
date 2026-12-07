"""Compute public semantic compatibility identity from public schemas, UI ABI and checked-in SDK API descriptors."""
import hashlib
import json

from schema_exports import schema_semantics


def canonical(value):
    return (json.dumps(value, ensure_ascii=False, sort_keys=True, separators=(",", ":")) + "\n").encode()


def digest(value):
    return hashlib.sha256(canonical(value)).hexdigest()


def api_descriptor(root, name, expected):
    value = json.loads((root / "contracts" / name).read_bytes())
    if set(value) != {"format", "version", "assembly", "declarations"} or \
            value["format"] != expected or value["version"] != 1 or not value["declarations"]:
        raise ValueError("Invalid public API descriptor")
    return value


def compatibility(root, schemas, ui):
    dotnet = api_descriptor(root, "sdk-public-api.json", "nexus.sdk.dotnet-public-api")
    frontend = api_descriptor(root, "sdk-frontend-api.json", "nexus.sdk.frontend-public-api")
    value = {"schemas": {name: schema_semantics(schema) for name, schema in schemas.items()},
             "ui": ui, "dotnetApi": dotnet, "frontendApi": frontend}
    return digest(value), value
