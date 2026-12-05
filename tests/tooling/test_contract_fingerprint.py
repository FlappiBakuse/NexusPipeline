import json
import os
from pathlib import Path
import shutil
import sys
import unittest
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tooling"))
from contract_codegen import expected_outputs, public_contract_files
from schema_exports import public_schemas


class ContractFingerprintTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(os.environ["NEXUS_TEST_ROOT"]) / ("fingerprint-" + uuid.uuid4().hex)
        for relative in ("contracts/schemas", "sdk/dotnet/Media", "sdk/frontend/src", "tooling/boundaries"):
            (self.root / relative).mkdir(parents=True)
        self.write("contracts/schemas/example.schema.json", {
            "$schema": "https://json-schema.org/draft/2020-12/schema",
            "$id": "https://schemas.nexuspipeline.invalid/1/example.schema.json",
            "type": "object", "properties": {"value": {"type": "string"},
                "shared": {"$ref": "shared.schema.json#/$defs/publicPart"},
                "outcome": {"$ref": "shared.schema.json#/properties/businessOutcome"}}, "required": ["value"]})
        self.write("contracts/schemas/shared.schema.json", {
            "$schema": "https://json-schema.org/draft/2020-12/schema",
            "$id": "https://schemas.nexuspipeline.invalid/1/shared.schema.json",
            "type": "object", "properties": {"privateValue": {"type": "string"},
                "businessOutcome": {"enum": ["succeeded", "failed"]}},
            "$defs": {"publicPart": {"type": "object", "properties": {"name": {"type": "string"}}}}})
        self.write("contracts/schemas/internal.schema.json", {
            "type": "object", "properties": {"privateValue": {"type": "string"}}})
        self.write("contracts/sdk-exports.json", {"format": "nexus.sdk.exports", "version": 1,
            "pluginRoots": ["example.schema.json"], "controlRoots": [], "internalRoots": ["internal.schema.json"],
            "sharedDocuments": ["shared.schema.json"], "sharedFragments": ["shared.schema.json#/$defs/publicPart",
                "shared.schema.json#/properties/businessOutcome"]})
        self.write("contracts/web-roots.json", {"format": "nexus.web.schema-roots", "version": 1,
            "types": ["example.schema.json"], "runtime": ["example.schema.json"]})
        for name, kind in (("sdk-public-api.json", "dotnet"), ("sdk-frontend-api.json", "frontend")):
            self.write("contracts/" + name, {"format": "nexus.sdk." + kind + "-public-api", "version": 1,
                "assembly": "fixture-shape-only", "declarations": ["initial-declaration"]})
        source = Path(__file__).resolve().parents[2]
        for relative in ("contracts/ui-elements.json", "contracts/ui-types.json", "tooling/contract_codegen.py",
                         "tooling/schema_exports.py", "tooling/contract_identity.py", "tooling/ui_codegen.py",
                         "tooling/sdk_frontend_surface.mjs", "tooling/boundaries/Program.cs",
                         "tooling/boundaries/PublicSdkSurface.cs",
                         "sdk/dotnet/NexusPipeline.Extensibility.csproj", "sdk/frontend/package.json",
                         "sdk/frontend/tsconfig.json", "sdk/frontend/build.mjs", "Directory.Build.props"):
            target = self.root / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source / relative, target)

    def write(self, relative, value):
        (self.root / relative).write_text(json.dumps(value), encoding="utf-8")

    def fingerprint(self):
        outputs = expected_outputs(self.root, shapes_only=False)
        return json.loads(outputs["contracts/fingerprint.json"])["contractFingerprint"]

    def test_invalidates_handshake(self):
        """public sdk changes invalidate the handshake without a version bump."""
        before = self.fingerprint()
        descriptor = self.root / "contracts/sdk-public-api.json"
        api = json.loads(descriptor.read_bytes())
        api["declarations"].append("public-method:System.String Added(Int32)")
        self.write("contracts/sdk-public-api.json", api)
        dotnet_changed = self.fingerprint()
        self.assertNotEqual(before, dotnet_changed)
        api = json.loads((self.root / "contracts/sdk-frontend-api.json").read_bytes())
        api["declarations"].append("export interface Added { value: string; }")
        self.write("contracts/sdk-frontend-api.json", api)
        frontend_changed = self.fingerprint()
        self.assertNotEqual(dotnet_changed, frontend_changed)
        catalog = json.loads((self.root / "contracts/ui-elements.json").read_bytes())
        catalog["elements"]["nexus-button"]["events"]["contract-test"] = "string"
        self.write("contracts/ui-elements.json", catalog)
        self.assertNotEqual(frontend_changed, self.fingerprint())
        outputs = expected_outputs(self.root, shapes_only=False)
        self.assertNotIn("sdk/dotnet/Protocol/Internal.g.cs", outputs)
        self.assertIn("sdk/dotnet/Protocol/SharedPublicPart.g.cs", outputs)
        self.assertFalse(any(key.startswith("contracts/sdk-public/") for key in outputs))
        self.assertNotIn("contracts/source-fingerprint.json", outputs)
        staged = public_contract_files(self.root)
        mirror = json.loads(staged["schemas/shared.schema.json"])
        self.assertEqual({"businessOutcome"}, set(mirror["properties"]))
        self.assertEqual(["succeeded", "failed"], mirror["properties"]["businessOutcome"]["enum"])
        self.assertEqual({}, mirror["not"])
        self.assertEqual({"publicPart"}, set(mirror["$defs"]))
        self.assertIn("src/platform/Serialization/Protocol/Internal.g.cs", outputs)

    def test_separates_identity(self):
        """generation is stable and internal or nonsemantic inputs do not change public compatibility."""
        before = self.fingerprint()
        for relative, text in expected_outputs(self.root, shapes_only=False).items():
            path = self.root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(text, encoding="utf-8", newline="\n")
        self.assertEqual(before, self.fingerprint())
        with (self.root / "tooling/contract_codegen.py").open("a", encoding="utf-8") as output:
            output.write("# no generated behavior changes\n")
        self.assertEqual(before, self.fingerprint())
        with (self.root / "sdk/frontend/build.mjs").open("a", encoding="utf-8") as output:
            output.write("// build provenance only\n")
        self.assertEqual(before, self.fingerprint())
        internal = json.loads((self.root / "contracts/schemas/internal.schema.json").read_bytes())
        internal["properties"]["privateValue"]["maxLength"] = 37
        self.write("contracts/schemas/internal.schema.json", internal)
        self.assertEqual(before, self.fingerprint())
        public = json.loads((self.root / "contracts/schemas/example.schema.json").read_bytes())
        public["description"] = "Author explanation only"
        self.write("contracts/schemas/example.schema.json", public)
        self.assertEqual(before, self.fingerprint())
        public["properties"]["value"]["maxLength"] = 12
        self.write("contracts/schemas/example.schema.json", public)
        self.assertNotEqual(before, self.fingerprint())

    def test_refuses_internal_reference_even_if_listed(self):
        schemas = {path.name: json.loads(path.read_bytes()) for path in (self.root / "contracts/schemas").glob("*.json")}
        exports = json.loads((self.root / "contracts/sdk-exports.json").read_bytes())
        reference = "internal.schema.json#/properties/privateValue"
        schemas["shared.schema.json"]["$defs"]["publicPart"]["properties"]["name"] = {"$ref": reference}
        exports["sharedFragments"].append(reference)
        with self.assertRaisesRegex(ValueError, "internal schema"):
            public_schemas(schemas, exports)

    def test_preserves_document(self):
        schemas = {path.name: json.loads(path.read_bytes()) for path in (self.root / "contracts/schemas").glob("*.json")}
        public = schemas["example.schema.json"]
        properties = public["properties"]
        properties["metadata"] = {"$ref": "shared.schema.json"}
        schemas["shared.schema.json"]["required"] = ["businessOutcome"]
        exports = json.loads((self.root / "contracts/sdk-exports.json").read_bytes())
        exports["sharedFragments"].append("shared.schema.json")
        results = []
        for order in (list(properties), list(reversed(properties))):
            public["properties"] = {key: properties[key] for key in order}
            result = public_schemas(schemas, exports)["shared.schema.json"]
            with self.subTest(order=order):
                self.assertNotIn("not", result)
                self.assertEqual("object", result["type"])
                self.assertEqual(["businessOutcome"], result["required"])
                self.assertEqual(schemas["shared.schema.json"]["properties"], result["properties"])
                self.assertEqual({"publicPart"}, set(result["$defs"]))
            results.append(result)
        self.assertEqual(results[0], results[1])
