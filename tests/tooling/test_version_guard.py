"""Mutate owned versions and exercise each Git input used by the guard."""
from hashlib import sha256
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import textwrap
import unittest

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tooling"))
import version_guard as guard


class VersionGuardTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.policy = json.loads((ROOT / guard.POLICY).read_bytes())

    def setUp(self):
        scratch = Path(os.environ.get("NEXUS_VERSION_GUARD_TEST_ROOT", tempfile.gettempdir()))
        scratch.mkdir(parents=True, exist_ok=True)
        self.temp = tempfile.TemporaryDirectory(dir=scratch)
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name) / "source"
        self.root.mkdir()

    def write(self, path, value):
        target = self.root / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(value.encode("utf-8") if isinstance(value, str) else value)

    def git(self, *args):
        return subprocess.check_output(["git", "-C", str(self.root), "-c", "core.autocrlf=false",
                                        *args]).decode().strip()

    def snapshot(self, parent=None):
        self.git("add", "--all")
        tree = self.git("write-tree")
        parents = ["-p", parent] if parent else []
        return self.git("-c", "user.name=Version Fixture", "-c", "user.email=fixture@example.invalid",
                        "commit-tree", tree, *parents, "-m", "Version fixture")

    def fixture(self):
        self.git("init", "-q")
        self.write_policy({
            "repository": self.policy["repository"], "cycle": "0.18.0-unreleased",
            "versions": {"product": "0.18.0", "minHost": "0.18.0"},
            "anchors": [{"path": "product.json", "version": "product", "json": ["version"]},
                        {"path": "compatibility.json", "version": "minHost", "json": ["minHostVersion"]}],
            "formats": {"default": 1, "overrides": {}},
            "domains": {"defaultOrdinal": 1, "overrides": {}},
            "apiOrdinals": {"default": 1, "overrides": {}},
        })
        self.write(guard.ENGINE, (ROOT / guard.ENGINE).read_bytes())
        self.write(guard.WORKFLOW, "name: version fixture\n")
        self.write("src/state.py", "schemaVersion = 1\n")
        self.write("product.json", '{"version":"0.18.0"}\n')
        self.write("compatibility.json", '{"minHostVersion":"0.18.0"}\n')
        base = self.snapshot()
        self.git("update-ref", "HEAD", base)
        return base

    def write_policy(self, policy):
        self.write(guard.POLICY, json.dumps(policy) + "\n")

    def current_policy(self):
        return json.loads((self.root / guard.POLICY).read_bytes())

    def scan_source(self, source, path="src/review.ts", formats=None, routes=None):
        policy = {
            "repository": self.policy["repository"], "cycle": self.policy["cycle"], "versions": {"product": "0.18.0"},
            "formats": {"default": 1, "overrides": formats or {}}, "domains": {"defaultOrdinal": 1, "overrides": {}},
            "apiOrdinals": {"default": 1, "overrides": routes or {}},
        }
        return guard.scan(policy, {path}, lambda _: textwrap.dedent(source).encode())

    def test_ordered_version_comparisons_require_an_explicit_reader_rule(self):
        source = """
            if (version <= 1) read(doc);
            if (version >= 1) read(doc);
            if (1 >= version) read(doc);
            if (schemaVersion < 2) read(doc);
            if (2 < doc["schemaVersion"]) read(doc);
        """
        self.assertEqual({2, 3, 4, 5, 6}, {error["line"] for error in self.scan_source(source)})
        format_id = "nexus.automation.bundle"
        formats = {format_id: {"current": 2, "legacyReadable": [1], "orderedReaders": [{"operator": ">=", "value": 1}]}}
        source = f"""
            if (doc.format === "{format_id}" && doc.version >= 1) read(doc);
            if (doc.format === "{format_id}" && 1 <= doc.version) read(doc);
            if (doc.format === "{format_id}" && doc.version <= 2) read(doc);
            if (doc.version >= 1) read(doc);
        """
        self.assertEqual({4, 5}, {error["line"] for error in self.scan_source(source, formats=formats)})

    def test_reader_overrides_require_positive_conjunctive_format(self):
        name = "nexus.automation.bundle"
        formats = {name: {"current": 2, "legacyReadable": [1]}}
        cases = {
            "src/review.ts": f"""
                if (doc.format === "{name}" && doc.version === 2) read(doc);
                if (doc.format !== "{name}" && doc.version === 2) read(doc);
                if (!(doc.format === "{name}") && doc.version === 2) read(doc);
                if ((doc.format === "{name}" || doc.format === "nexus.other") && doc.version === 2) read(doc);
                if (doc.format === "{name}" && doc.version === 2 || other) read(doc);
                if (id === (doc.format === "{name}") && doc.version === 2) read(doc);
            """,
            "src/review.py": f"""
                if doc.format == "{name}" and doc.version == 2: read(doc)
                if doc.format != "{name}" and doc.version == 2: read(doc)
                if not (doc.format == "{name}") and doc.version == 2: read(doc)
                if (doc.format == "{name}" or doc.format == "nexus.other") and doc.version == 2: read(doc)
            """,
        }
        for path, source in cases.items():
            with self.subTest(path=path):
                self.assertEqual(set(range(3, len(textwrap.dedent(source).splitlines()) + 1)),
                                 {error["line"] for error in self.scan_source(source, path, formats=formats)})

    def test_case_reader_override_requires_exact_non_fallthrough_case(self):
        name = "nexus.automation.bundle"
        formats = {name: {"current": 2, "legacyReadable": [1]}}
        source = f"""
            switch (doc.format) {{
              case "{name}": if (doc.version === 2) read(doc); break;
              case "nexus.other": if (doc.version === 2) read(doc); break;
            }}
            switch (doc.format) {{
              case "nexus.other":
              case "{name}": if (doc.version === 2) read(doc); break;
            }}
        """
        self.assertEqual({4, 8}, {error["line"] for error in self.scan_source(source, formats=formats)})
        python = f"""
            match doc.format:
                case "{name}":
                    if doc.version == 2: read(doc)
                case "{name}" | "nexus.other":
                    if doc.version == 2: read(doc)
        """
        self.assertEqual({6}, {error["line"] for error in self.scan_source(python, "src/review.py", formats=formats)})

    def test_route_overrides_match_complete_path_segments(self):
        source = """
            const known = "/control/v2/records";
            const knownChild = "/control/v2/records/summary?limit=2#top";
            const unrelated = "/control/v2/records+archive";
            const alsoUnrelated = "/control/v2/records~archive";
            const ambiguous = "/control/v2/records/../other";
            const unknown = `/control/v2/records/${suffix}`;
        """
        self.assertEqual({4, 5, 6, 7}, {
            error["line"] for error in self.scan_source(source, routes={"/control/v2/records": 2})
        })

    def test_application_manifest_version_projections_are_bound_to_props(self):
        path = "tooling/application_manifest.py"
        source = """
            def product_version(root, source_rows):
                name = 'Directory.Build.props'
                data = (root / name).read_bytes()
                version = ET.fromstring(data).findtext('./PropertyGroup/Version')
                return version

            def create_manifest(root, source_rows):
                version = product_version(root, source_rows)
                other = "0.19.0"
                return dict(hostVersion=version, productVersion=version)
        """
        source = textwrap.dedent(source)
        self.assertEqual([], self.scan_source(source, path))
        for old, new in (
            ("hostVersion=version", "hostVersion=other"),
            ("productVersion=version", 'productVersion="0.19.0"'),
            ("productVersion=version", "productVersion=other"),
            ("version = product_version(root, source_rows)", 'version = "0.19.0"'),
            ("return version", 'return "0.19.0"'),
            ("Directory.Build.props", "Other.props"),
            ("def create_manifest", 'product_version = lambda *args: "0.19.0"\n\ndef create_manifest'),
        ):
            with self.subTest(replacement=new):
                self.assertTrue(self.scan_source(source.replace(old, new), path))

    def ticket(self, base, *paths):
        return {"repository": self.policy["repository"], "baseCommit": base,
                "files": {path: sha256((self.root / path).read_bytes()).hexdigest() for path in paths}}

    def approval(self, record, path=None):
        path = path or self.root.parent / "approval.json"
        path.write_text(json.dumps(record), encoding="utf-8")
        return path

    def test_live_frozen_tree(self):
        self.assertEqual([], guard.inspect(ROOT, frozen=guard.GitView(ROOT).paths()))

    def test_real_anchors_and_formats_reject_bumps_and_downgrades(self):
        view = guard.GitView(ROOT)
        paths = view.paths()
        if self.policy["repository"].endswith("-Plugins"):
            cases = [
                ("plugins/specialized/baah/extension.json", '"packageVersion": "0.5.0"', "0.5.0", ("0.5.1", "0.4.9")),
                ("tooling/plugin_preview_assemble.py", '"schemaVersion": 1', "1", ("2", "0")),
                ("contracts/sdk-source-lock.json", '"sdkVersion": "0.1.0"', "0.1.0", ("0.2.0", "0.0.9")),
                ("plugins/managed/custom-wallpaper/Wallpaper.csproj", 'Version="[0.1.0]"', "0.1.0", ("0.2.0", "0.0.9")),
            ]
        else:
            cases = [
                ("src/platform/Storage/Sqlite/NexusStateDatabase.cs", "Version = 1;", "1", ("2", "0")),
                ("src/platform/Storage/Sqlite/NexusStateDatabase.cs", "PRAGMA user_version={Version}", "{Version}", ("2", "0")),
                ("src/platform/Security/UserSecretProtector.cs", "nexus.secret.protection/1/", "/1/", ("/2/", "/0/")),
                ("tooling/update_recipe.py", "readerProtocol=1", "1", ("2", "0")),
                ("sdk/dotnet/NexusPipeline.Extensibility.csproj", "<Version>0.1.0", "0.1.0", ("0.2.0", "0.0.9")),
                ("apps/web/package-lock.json", '"version": "0.18.0"', "0.18.0", ("0.19.0", "0.17.0")),
                ("apps/host/app.manifest", 'version="0.18.0.0"', "0.18.0.0", ("0.19.0.0", "0.17.0.0")),
            ]
        for path, old, token, replacements in cases:
            source = view.read(path).decode("utf-8")
            self.assertIn(old, source)
            line = source[:source.index(old)].count("\n") + 1
            for replacement in replacements:
                with self.subTest(path=path, replacement=replacement):
                    mutant = source.replace(old, old.replace(token, replacement), 1).encode()

                    def read(name):
                        return mutant if name == path else view.read(name)

                    errors = guard.check_view(self.policy, paths, read, {path})
                    self.assertIn(("VERSION_CHANGE_REQUIRES_APPROVAL", path, line, "STOP_AND_ASK_USER"),
                                  {(e["code"], e["path"], e["line"], e["requiredAction"]) for e in errors})

    def test_unknown_extension_manifest(self):
        if "extensionManifests" not in self.policy:
            self.skipTest("Only Plugins owns extension manifests")
        view = guard.GitView(ROOT)
        path = "plugins/specialized/undeclared/extension.json"
        errors = guard.check_view(self.policy, view.paths() | {path}, view.read, set())
        self.assertEqual([("VERSION_OWNER_UNKNOWN", path)], [(e["code"], e["path"]) for e in errors])

    def test_new_versions_and_external_versions(self):
        self.fixture()
        self.write("tests/fixtures/rejection.json", '{"schemaVersion":2,"readerProtocol":3}\n')
        self.write("src/deps.csproj", '<Project><PackageReference Include="Other" Version="8.0.0" /></Project>\n')
        self.write("src/package-lock.json", '{"version":"0.18.0","packages":{"node_modules/dep":'
                   '{"version":"98.7.6"},"":{"name":"host","version":"0.18.0"}}}\n')
        self.write("src/contract.json", '{"contractFingerprint":"' + "a" * 64 + '","jsonrpc":"2.0"}\n')
        self.assertEqual([], guard.inspect(self.root))
        self.write("src/new.ts", "const state = {\n  schemaVersion: 2,\n  domain: 'nexus-foo-v2',\n};\n")
        errors = guard.inspect(self.root)
        self.assertEqual([2, 3], [e["line"] for e in errors])
        self.write("src/next.schema.json", '{"properties":{"schemaVersion":{\n"description":"Version",\n"const":2}}}\n')
        self.write("src/package-lock.json", '{"version":"0.18.0","packages":{"":{"version":"0.19.0"}}}\n')
        errors = guard.inspect(self.root)
        self.assertIn(("src/next.schema.json", 3), {(e["path"], e["line"]) for e in errors})
        self.assertIn(("src/package-lock.json", "0.19.0"), {(e["path"], e["new"]) for e in errors})

    def test_deleted_and_mismatched_projection(self):
        self.fixture()
        policy = self.current_policy()
        path = "src/projection.json"
        policy["anchors"].append({"path": path, "version": "product", "json": ["item", "version"]})
        self.write_policy(policy)
        self.write(path, '{"item":{"version":"0.18.0"}}\n')
        self.git("update-ref", "HEAD", self.snapshot(self.git("rev-parse", "HEAD")))
        self.write(path, '{"item":{\n"version":"0.19.0","other":true}}\n')
        errors = guard.inspect(self.root)
        self.assertIn(("VERSION_PROJECTION_MISMATCH", 2), {(e["code"], e["line"]) for e in errors})
        self.write(path, '{"item": {"version":"0.18.0","version":"0.19.0"}}\n')
        self.assertEqual("VERSION_DECLARATION_MISSING", guard.inspect(self.root)[0]["code"])
        (self.root / path).unlink()
        self.assertEqual("VERSION_DECLARATION_MISSING", guard.inspect(self.root)[0]["code"])

    def test_rejects_nonliteral_version_assignments_and_domain_joins(self):
        self.fixture()
        for expression in ("1 + 1", "OtherVersion", "1 - 1", "1 * 2", "1\n    + 1"):
            with self.subTest(expression=expression):
                self.write("src/state.py", f"schemaVersion = {expression}\n")
                self.assertIn("VERSION_OWNER_UNKNOWN", {error["code"] for error in guard.inspect(self.root)})
        self.write("src/state.py", "schemaVersion = 1\n")
        for suffix in ("cs", "py", "ts", "js"):
            with self.subTest(suffix=suffix):
                path = f"src/domain.{suffix}"
                self.write(path, 'domain = (\n    "nexus-foo-" +\n    "v2"\n)\nschemaVersion = OtherVersion\n')
                errors = guard.inspect(self.root)
                self.assertEqual({2, 5}, {error["line"] for error in errors if error["path"] == path})
                (self.root / path).unlink()
        self.write("src/domain.py", 'domain = ("nexus-"\n "foo"\n "-v2")\n')
        self.assertEqual("VERSION_OWNER_UNKNOWN", guard.inspect(self.root)[0]["code"])

    def test_comments_preserve_diagnostic_lines(self):
        self.fixture()
        self.write("src/state.py", "# schemaVersion = 9\nschemaVersion = 1 # schemaVersion = 2\n")
        self.assertEqual([], guard.inspect(self.root))
        self.write("src/state.py", "# schemaVersion = 1\n\nschemaVersion = 2\n")
        errors = guard.inspect(self.root)
        self.assertEqual(("VERSION_CHANGE_REQUIRES_APPROVAL", 3), (errors[0]["code"], errors[0]["line"]))
        self.write("src/state.py", "schemaVersion = 1\n")
        self.write("src/source.ts", '/* schemaVersion = 2\n * "nexus-fake-v9"\n */\n'
                   'const url = "https://example.invalid"; // schemaVersion = 3\n'
                   'const schemaVersion = 2;\n')
        self.assertEqual([5], [error["line"] for error in guard.inspect(self.root)])

    def test_ci_bootstrap_requires_exact_external_approval_and_scans_both_trees(self):
        self.git("init", "-q")
        self.write("README.md", "Legacy baseline\n")
        base = self.snapshot()
        self.fixture()
        policy = json.loads((self.root / guard.POLICY).read_bytes())
        head = self.snapshot(base)
        approval = self.root.parent / "approval.json"

        def record_for(head, target):
            return dict(repository=policy["repository"], base=base, head=head, target=target,
                        approver="maintainer", reason="Reviewed initial baseline", paths=list(guard.PROTECTED), bootstrap=True)

        def inspect(head, target=None, approval_path=approval):
            return guard.inspect(self.root, mode="ci", base=base, head=head, target=target, approval=approval_path)

        self.assertEqual("VERSION_BASE_UNAVAILABLE", inspect(head)[0]["code"])
        for field, value in (("base", "f" * 40), ("head", "f" * 40), ("target", "f" * 40), ("bootstrap", 1),
                             ("repository", "foreign/repo"), ("paths", [guard.ENGINE]), ("approver", "")):
            approval.write_text(json.dumps({**record_for(head, head), field: value}), encoding="utf-8")
            self.assertEqual("VERSION_BASE_UNAVAILABLE", inspect(head)[0]["code"], field)
        approval.write_text(json.dumps(record_for(head, head)), encoding="utf-8")
        self.assertEqual([], inspect(head))
        self.write("approval.json", approval.read_bytes())
        self.assertEqual("VERSION_BASE_UNAVAILABLE", inspect(head, approval_path=self.root / "approval.json")[0]["code"])
        (self.root / "approval.json").unlink()
        self.write("src/state.py", "schemaVersion = 1 + 1\n")
        mutant = self.snapshot(base)
        target = self.git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                          "commit-tree", head + "^{tree}", "-p", base, "-p", mutant, "-m", "Merge")
        approval.write_text(json.dumps(record_for(mutant, target)), encoding="utf-8")
        self.assertIn("VERSION_OWNER_UNKNOWN", {e["code"] for e in inspect(mutant, target)})

    def test_partial_staging(self):
        self.fixture()
        self.write("src/state.py", "\nschemaVersion = 2\n")
        self.git("add", "src/state.py")
        self.write("src/state.py", "schemaVersion = 1\n")
        self.assertEqual([], guard.inspect(self.root))
        errors = guard.inspect(self.root, mode="staged")
        self.assertEqual(("VERSION_CHANGE_REQUIRES_APPROVAL", 2), (errors[0]["code"], errors[0]["line"]))

    def test_initial_format_can_move_and_change_surrounding_fields(self):
        base = self.fixture()
        self.write("src/original.vue", """
            export const state = { schemaVersion: 1, version: 1, name: "original" }
            export const route = "/control/v1/records";
        """)
        self.git("update-ref", "HEAD", self.snapshot(base))
        moved = self.root / "src/moved.ts"
        (self.root / "src/original.vue").rename(moved)
        self.write("src/moved.ts", "\n" + moved.read_text(encoding="utf-8").replace('name: "original"', 'label: "changed"'))
        self.assertEqual([], guard.inspect(self.root))

    def test_plain_version_and_dynamic_route_are_guarded(self):
        self.fixture()
        self.write("src/new.ts", 'const data = { version: 2 };\nconst route = "control/v" + n;\n')
        self.assertEqual(
            {("VERSION_CHANGE_REQUIRES_APPROVAL", 1), ("VERSION_OWNER_UNKNOWN", 2)},
            {(error["code"], error["line"]) for error in guard.inspect(self.root)},
        )
        self.write("src/new.ts", 'const data = {\n  version: currentVersion,\n};\n')
        self.assertEqual([("VERSION_OWNER_UNKNOWN", 2)], [(e["code"], e["line"]) for e in guard.inspect(self.root)])

    def test_sibling_changes_in_schemas_and_generated_sources(self):
        base = self.fixture()
        sources = {
            "src/bundle.schema.json": '{"properties":{"version":{"const":1},"name":{"type":"string"}}}\n',
            "src/schemas.generated.ts": 'export const schema = {"properties":{"version":{"const":1},"name":{}}};\n',
            "src/wire.generated.ts": 'export type Wire = { version: 1; name: string };\n',
        }
        for path, source in sources.items():
            self.write(path, source)
        self.git("update-ref", "HEAD", self.snapshot(base))
        for path, source in sources.items():
            self.write(path, "\n\n" + source.replace("name", "label"))
        self.assertEqual([], guard.inspect(self.root))
        for path, source in sources.items():
            with self.subTest(path=path):
                self.write(path, "\n\n" + source.replace("1", "2"))
                self.assertEqual([("VERSION_CHANGE_REQUIRES_APPROVAL", path, 3)],
                                 [(e["code"], e["path"], e["line"]) for e in guard.inspect(self.root)])
                self.write(path, source)

    def test_product_rollover_and_independent_minimum_host(self):
        base = self.fixture()
        policy = self.current_policy()
        policy["cycle"] = "0.19.0-unreleased"
        policy["versions"]["product"] = "0.19.0"
        self.write_policy(policy)
        ticket = self.approval(self.ticket(base, guard.POLICY))
        self.assertEqual("VERSION_POLICY_CHANGED", guard.inspect(self.root)[0]["code"])

        def inspect_candidate():
            return guard.inspect(self.root, mode="ci", base=base, head=self.snapshot(base), approval=ticket)

        errors = inspect_candidate()
        self.assertEqual([("product.json", "0.19.0", "0.18.0")], [(e["path"], e["old"], e["new"]) for e in errors])
        self.write("product.json", '{"version":"0.19.0"}\n')
        self.assertEqual([], inspect_candidate())
        self.write("src/runtime.ts", 'const hostVersion = "0.18.0";\n')
        self.assertEqual("VERSION_CHANGE_REQUIRES_APPROVAL", inspect_candidate()[0]["code"])

    def test_format_override_is_scoped_and_legacy_is_read_only(self):
        self.fixture()
        policy = self.current_policy()
        format_id = "nexus.automation.bundle"
        policy["formats"]["overrides"][format_id] = {"current": 2, "legacyReadable": [1]}
        self.write_policy(policy)
        self.write("src/bundle.schema.json", json.dumps({"properties": {
            "version": {"enum": [1, 2]}, "sibling": {}, "format": {"type": "string", "const": format_id},
        }}))
        self.write("src/bundle.ts", f"""
            const bundle = {{ version: 2, other: {{ enabled: true }}, format: "{format_id}" }};
            const positional = Bundle("{format_id}", 2);
            if (bundle.format === "{format_id}" && bundle.version === 1) read(bundle);
        """)
        self.assertEqual([], guard.inspect(self.root, frozen=guard.GitView(self.root).paths()))
        self.write("src/bundle.ts", f"""
            const bundle = {{ format: "{format_id}", version: 1 }};
            const other = {{ format: "nexus.unrelated", version: 2 }};
            const adjacent = {{ version: 2 }};
            const misleading = {{ format: "{format_id}", nested: {{ version: 2 }} }};
            const copy = {{ note: 'format: "{format_id}"', version: 2 }};
        """)
        errors = guard.inspect(self.root, frozen=guard.GitView(self.root).paths())
        self.assertEqual({2, 3, 4, 5, 6}, {e["line"] for e in errors})

    def test_domain_and_route_overrides_are_scoped(self):
        self.fixture()
        policy = self.current_policy()
        policy["domains"]["overrides"]["nexus.example"] = 2
        policy["apiOrdinals"]["overrides"]["/control/v2/records"] = 2
        self.write_policy(policy)
        self.write("src/domains.ts", """
            const allowed = ["nexus.example-v2", "nexus.example/2", "/control/v2/records/id"];
            const domains = ["nexus.example.other-v2", "windows-user-dpapi-utf8/2", "payload-manifest/v2"];
            const route = "/control/v2";
            const sibling = "/control/v2/records-other";
        """)
        errors = guard.inspect(self.root, frozen=guard.GitView(self.root).paths())
        self.assertEqual([3, 3, 3, 4, 5], [e["line"] for e in errors])

    def test_ci_hash_ticket_checks_exact_bytes_and_candidate_content(self):
        base = self.fixture()
        self.write(guard.WORKFLOW, "name: approved workflow\n")
        policy = self.current_policy()
        policy["formats"]["overrides"]["nexus.new-format"] = {
            "current": 2, "legacyReadable": [], "orderedReaders": [{"operator": ">=", "value": 2}],
        }
        self.write_policy(policy)
        self.write("src/new.ts", """
            if (doc.format === "nexus.new-format" && doc.version >= 2) read(doc);
        """)
        head = self.snapshot(base)
        record = self.ticket(base, guard.POLICY, guard.WORKFLOW)

        def inspect_candidate(ticket, commit=head):
            return guard.inspect(self.root, mode="ci", base=base, head=commit, approval=ticket)

        self.assertEqual([], inspect_candidate(self.approval(record)))
        in_repo = self.approval(record, self.root / "approval.json")
        self.assertEqual("VERSION_POLICY_CHANGED", inspect_candidate(None)[0]["code"])
        self.assertEqual("VERSION_POLICY_CHANGED", inspect_candidate(in_repo)[0]["code"])
        for bad_record in ({**record, "baseCommit": "f" * 40},
                           {**record, "files": {guard.POLICY: record["files"][guard.POLICY]}},
                           {**record, "files": {**record["files"], guard.WORKFLOW: "0" * 64}}):
            self.assertEqual("VERSION_POLICY_CHANGED", inspect_candidate(self.approval(bad_record))[0]["code"])
        approval = self.approval(record)
        self.write("src/state.py", "schemaVersion = 2\n")
        self.assertEqual("VERSION_CHANGE_REQUIRES_APPROVAL", inspect_candidate(approval, self.snapshot(base))[0]["code"])

    def test_cli_approval_flag_and_environment(self):
        base = self.fixture()
        self.write(guard.WORKFLOW, "name: approved workflow\n")
        ticket = self.approval(self.ticket(base, guard.WORKFLOW))
        command = [sys.executable, "-B", str(self.root / guard.ENGINE), "--json"]
        self.git("add", guard.WORKFLOW)
        for mode in ("working-tree", "staged"):
            with self.subTest(mode=mode):
                args = command + ["--mode", mode]
                result = subprocess.run(args + ["--approval", str(ticket)], cwd=self.root,
                                        capture_output=True, encoding="utf-8")
                self.assertEqual(2, result.returncode, result.stderr)
                self.assertIn("--approval", result.stderr)
                result = subprocess.run(args, cwd=self.root, env=dict(os.environ, NEXUS_VERSION_APPROVAL=str(ticket)),
                                        capture_output=True, encoding="utf-8")
                self.assertEqual(1, result.returncode, result.stderr)
                self.assertEqual("VERSION_POLICY_CHANGED", json.loads(result.stdout)[0]["code"])
                errors = guard.inspect(self.root, mode=mode, approval=ticket)
                self.assertEqual("VERSION_POLICY_CHANGED", errors[0]["code"])

    def test_ci_requires_trusted_baseline_and_external_approval(self):
        base = self.fixture()
        for path in guard.PROTECTED:
            with self.subTest(path=path):
                prior = (self.root / path).read_bytes()
                self.write(path, prior + b"\n")
                head = self.snapshot(base)
                self.assertIn("VERSION_POLICY_CHANGED", {e["code"] for e in guard.inspect(self.root)})
                errors = guard.inspect(self.root, mode="ci", base=base, head=head)
                self.assertEqual(("VERSION_POLICY_CHANGED", path), (errors[0]["code"], errors[0]["path"]))
                record = {"repository": self.policy["repository"], "base": base, "head": head,
                          "target": head, "paths": [path], "approver": "maintainer", "reason": "Reviewed change"}
                self.write("approval.json", json.dumps(record))
                self.assertEqual("VERSION_POLICY_CHANGED", guard.inspect(
                    self.root, mode="ci", base=base, head=head, approval=self.root / "approval.json")[0]["code"])
                (self.root / "approval.json").unlink()
                approval = self.root.parent / "approval.json"
                approval.write_text(json.dumps(record), encoding="utf-8")
                self.assertEqual([], guard.inspect(self.root, mode="ci", base=base, head=head, approval=approval))
                self.assertEqual("VERSION_BASE_UNAVAILABLE", guard.inspect(
                    self.root, mode="ci", base="a" * 40, head=head)[0]["code"])
                self.write(path, prior)

    def test_workflow_validates_bootstrap_record_before_using_pr_engine(self):
        workflow = (ROOT / guard.WORKFLOW).read_text(encoding="utf-8")
        inline = textwrap.dedent(workflow.split("python -I - <<'PY'\n", 1)[1].split("\n          PY", 1)[0])
        record = dict(repository=self.policy["repository"], base="a" * 40, head="b" * 40, target="c" * 40,
                      bootstrap=True, approver="maintainer", reason="Reviewed bootstrap", paths=list(guard.PROTECTED))
        env = dict(os.environ, GITHUB_REPOSITORY=record["repository"], PR_BASE_SHA=record["base"],
                   PR_HEAD_SHA=record["head"], VERSION_GUARD_TARGET=record["target"], PYTHONIOENCODING="utf-8")

        for candidate in ("", json.dumps({**record, "bootstrap": 1}), json.dumps({**record, "head": "d" * 40}),
                          json.dumps({**record, "paths": []}), json.dumps(record)):
            with self.subTest(candidate=candidate):
                result = subprocess.run([sys.executable, "-I", "-B", "-X", "utf8", "-c", inline],
                                        env=dict(env, APPROVAL_RECORD=candidate), capture_output=True, encoding="utf-8")
                if candidate == json.dumps(record):
                    self.assertEqual(0, result.returncode, result.stderr)
                else:
                    self.assertNotEqual(0, result.returncode)
                    self.assertEqual("VERSION_BASE_UNAVAILABLE", json.loads(result.stdout)[0]["code"])

    def test_ci_checks_merge_tree(self):
        base = self.fixture()
        head = self.snapshot(base)
        self.write("src/state.py", "schemaVersion = 2\n")
        tree = self.snapshot(base) + "^{tree}"
        target = self.git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                          "commit-tree", tree, "-p", base, "-p", head, "-m", "Merge")
        self.write("src/state.py", "schemaVersion = 1\n")
        self.assertEqual("VERSION_CHANGE_REQUIRES_APPROVAL", guard.inspect(
            self.root, mode="ci", base=base, head=head, target=target)[0]["code"])

    def test_cli_emits_actionable_diagnostics(self):
        self.fixture()
        self.write("src/state.py", "schemaVersion = 2\n")
        result = subprocess.run([sys.executable, "-B", str(self.root / guard.ENGINE), "--json"],
                                cwd=self.root, capture_output=True, encoding="utf-8")
        self.assertNotEqual(0, result.returncode)
        self.assertIn("::error file=src/state.py,line=1::", result.stderr)
        diagnostic, = json.loads(result.stdout)
        self.assertEqual("STOP_AND_ASK_USER", diagnostic["requiredAction"])
        self.assertIn("暂停本次版本变更", diagnostic["instruction"])


if __name__ == "__main__":
    unittest.main()
