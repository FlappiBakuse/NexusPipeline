"""Mutate owned versions and exercise each Git input used by the guard."""
import json
import os
from pathlib import Path
import shutil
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
        self.write(guard.POLICY, json.dumps({
            "repository": self.policy["repository"], "cycle": self.policy["cycle"], "declarations": [{
                "id": "test-format", "owner": "tests", "cycle": self.policy["cycle"],
                "value": "1", "affected": ["test storage"],
                "selectors": [{"path": "src/state.py", "pattern": r"schemaVersion = (?P<value>\d+)", "lines": [1]}],
            }],
        }))
        self.write(guard.ENGINE, (ROOT / guard.ENGINE).read_bytes())
        self.write(guard.WORKFLOW, "name: version fixture\n")
        self.write("src/state.py", "schemaVersion = 1\n")
        base = self.snapshot()
        self.git("update-ref", "HEAD", base)
        return base

    def mutate(self, path, old, new):
        source = (ROOT / path).read_text(encoding="utf-8")
        self.assertIn(old, source)
        line = source[:source.index(old)].count("\n") + 1
        self.write(path, source.replace(old, new, 1))
        return line

    def test_real_declarations(self):
        paths = {selector["path"] for entry in self.policy["declarations"] for selector in entry["selectors"]}
        for path in paths:
            self.write(path, (ROOT / path).read_bytes())
        self.write(guard.POLICY, (ROOT / guard.POLICY).read_bytes())
        self.assertEqual([], guard.inspect(self.root, frozen=paths))
        fingerprint = "contracts/sdk-source-lock.json" if self.policy["repository"].endswith("-Plugins") else "contracts/fingerprint.json"
        original = json.loads((ROOT / fingerprint).read_bytes())["contractFingerprint"]
        self.mutate(fingerprint, original, "f" * 64)
        self.assertEqual([], guard.inspect(self.root, frozen=paths))
        if "extensionManifests" in self.policy:
            added = "plugins/specialized/undeclared/extension.json"
            self.write(added, '{"packageVersion":"0.5.0","minHostVersion":"0.18.0"}\n')
            self.assertEqual([("VERSION_OWNER_UNKNOWN", added)],
                             [(e["code"], e["path"]) for e in guard.inspect(self.root, frozen=paths | {added})])
        if self.policy["repository"].endswith("-Plugins"):
            cases = [
                ("plugins/specialized/baah/extension.json", '"packageVersion": "0.5.0"', "0.5.0", ("0.5.1", "0.4.9")),
                ("tooling/plugin_preview_assemble.py", '"schemaVersion": 1', "1", ("2", "0")),
                ("contracts/sdk-source-lock.json", '"sdkVersion": "0.1.0"', "0.1.0", ("0.2.0", "0.0.9")),
            ]
        else:
            cases = [
                ("src/platform/Storage/Sqlite/NexusStateDatabase.cs", "Version = 1;", "1", ("2", "0")),
                ("src/platform/Storage/Sqlite/NexusStateDatabase.cs", "PRAGMA user_version={Version}", "{Version}", ("2", "0")),
                ("src/platform/Security/UserSecretProtector.cs", "nexus.secret.protection/1/", "/1/", ("/2/", "/0/")),
                ("tooling/update_recipe.py", "readerProtocol=1", "1", ("2", "0")),
                ("sdk/dotnet/NexusPipeline.Extensibility.csproj", "<Version>0.1.0", "0.1.0", ("0.2.0", "0.0.9")),
                ("apps/web/package-lock.json", '"version": "0.18.0"', "0.18.0", ("0.19.0", "0.17.0")),
            ]
        for path, old, token, replacements in cases:
            for replacement in replacements:
                with self.subTest(path=path, replacement=replacement):
                    line = self.mutate(path, old, old.replace(token, replacement))
                    errors = guard.inspect(self.root, frozen=paths)
                    self.assertTrue(any(e["code"] == "VERSION_CHANGE_REQUIRES_APPROVAL" and
                                        e["path"] == path and e["line"] == line and
                                        e["requiredAction"] == "STOP_AND_ASK_USER" for e in errors), errors)
            self.write(path, (ROOT / path).read_bytes())

    def test_new_versions_and_external_versions(self):
        self.fixture()
        self.write("tests/fixtures/rejection.json", '{"schemaVersion":2,"readerProtocol":3}\n')
        self.write("src/adapter.py", 'bundleVersion = "6.0"\nhttp = "HTTP/1.1"\nsequence = 2\n')
        self.write("src/deps.csproj", '<PackageReference Include="Other" Version="8.0.0" />\n')
        self.write("src/package-lock.json", '{"version":"0.18.0","packages":{"node_modules/dep":'
                   '{"version":"98.7.6"},"":{"name":"host","version":"0.18.0"}}}\n')
        self.write("src/contract.json", '{"contractFingerprint":"' + "a" * 64 + '","jsonrpc":"2.0"}\n')
        self.assertEqual([], guard.inspect(self.root))
        self.write("src/new.ts", "const state = {\n  schemaVersion: 2,\n  domain: 'nexus-foo-v2',\n};\n")
        errors = guard.inspect(self.root)
        self.assertEqual([2, 3], [e["line"] for e in errors if e["code"] == "NEW_VERSION_ABOVE_INITIAL"])
        self.write("src/next.schema.json", '{"properties":{"schemaVersion":{\n"description":"Version",\n"const":2}}}\n')
        self.write("src/package-lock.json", '{"version":"0.18.0","packages":{"":{"version":"0.19.0"}}}\n')
        errors = guard.inspect(self.root)
        self.assertIn(("src/next.schema.json", 3), {(e["path"], e["line"]) for e in errors})
        self.assertIn(("src/package-lock.json", "0.19.0"), {(e["path"], e["new"]) for e in errors})

    def test_deleted_and_mismatched_projection(self):
        self.fixture()
        policy = json.loads((self.root / guard.POLICY).read_bytes())
        policy["declarations"][0]["selectors"].append({
            "path": "src/projection.py", "pattern": r"schemaVersion = (?P<value>\d+)", "lines": [1],
        })
        self.write(guard.POLICY, json.dumps(policy))
        self.write("src/projection.py", "schemaVersion = 1\n")
        self.git("update-ref", "HEAD", self.snapshot(self.git("rev-parse", "HEAD")))
        self.write("src/projection.py", "\nschemaVersion = 0\n")
        errors = guard.inspect(self.root)
        self.assertIn(("VERSION_PROJECTION_MISMATCH", 2), {(e["code"], e["line"]) for e in errors})
        self.write("src/projection.py", "schemaFormat = 1\n")
        self.assertEqual("VERSION_DECLARATION_MISSING", guard.inspect(self.root)[0]["code"])
        (self.root / "src/projection.py").unlink()
        self.assertEqual("VERSION_DECLARATION_MISSING", guard.inspect(self.root)[0]["code"])

    def test_rejects_nonliteral_version_assignments_and_domain_joins(self):
        self.fixture()
        for expression in ("1 + 1", "OtherVersion", "1 - 1", "1 * 2"):
            with self.subTest(expression=expression):
                self.write("src/state.py", f"schemaVersion = {expression}\n")
                self.assertIn("VERSION_DECLARATION_MISSING", {error["code"] for error in guard.inspect(self.root)})
                self.assertIn("VERSION_OWNER_UNKNOWN", {error["code"] for error in guard.inspect(self.root)})
        self.write("src/state.py", "schemaVersion = 1\n")
        for suffix in ("cs", "py", "ts", "js"):
            with self.subTest(suffix=suffix):
                path = f"src/state.{suffix}" if suffix != "py" else "src/domain.py"
                self.write(path, """domain = (
                    "nexus-foo-" +
                    "v2"
                )
                schemaVersion = OtherVersion
                """)
                errors = guard.inspect(self.root)
                self.assertEqual({2, 5}, {error["line"] for error in errors if error["path"] == path})
                (self.root / path).unlink()
        self.write("src/domain.py", 'domain = ("nexus-foo-"\n "v2")\n')
        self.assertEqual("VERSION_OWNER_UNKNOWN", guard.inspect(self.root)[0]["code"])
        self.write("src/domain.py", 'domain = ("nexus-"\n "foo"\n "-v2")\n')
        self.assertEqual("VERSION_OWNER_UNKNOWN", guard.inspect(self.root)[0]["code"])
        self.write("src/multiline.ts", "const schemaVersion =\n    1 + 1;\nconst snapshot = { schemaVersion: OtherVersion };\n")
        self.assertEqual({2, 3}, {error["line"] for error in guard.inspect(self.root)
                                  if error["path"] == "src/multiline.ts"})
        if self.policy["repository"].endswith("-Plugins"):
            return
        path = "src/platform/Storage/Sqlite/NexusStateDatabase.cs"
        for expression in ("1 + 1", "AnotherVersion", "1\n        + 1"):
            with self.subTest(expression=expression):
                self.mutate(path, "Version = 1;", f"Version = {expression};")
                def read(name):
                    return (self.root / name).read_bytes() if (self.root / name).is_file() else (ROOT / name).read_bytes()

                errors, _ = guard.declaration_errors(self.policy, read)
                self.assertTrue(any(error["path"] == path and error["code"] == "VERSION_DECLARATION_MISSING"
                                    for error in errors), errors)

    def test_comments_preserve_line_numbers_and_cannot_satisfy_selectors(self):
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
        for suffix, comments in (("cs", "// schemaVersion = 1\n/* schemaVersion = 1 */\n"),
                                 ("js", "// schemaVersion = 1\n/* schemaVersion = 1 */\n")):
            path = "src/owned." + suffix
            policy = json.loads((self.root / guard.POLICY).read_bytes())
            policy["declarations"][0]["selectors"] = [
                {"path": path, "pattern": r"schemaVersion = (?P<value>\d+)", "lines": [3]},
            ]
            self.write(path, comments + "schemaVersion = 2;\n")
            errors, _ = guard.declaration_errors(policy, guard.GitView(self.root).read)
            self.assertEqual([("VERSION_CHANGE_REQUIRES_APPROVAL", 3)], [(e["code"], e["line"]) for e in errors])

    def test_contexts_detect_a_duplicate_in_place_of_another_projection(self):
        self.fixture()
        policy = json.loads((self.root / guard.POLICY).read_bytes())
        selector = policy["declarations"][0]["selectors"][0]
        selector.update(lines=[1, 2], contexts=[["def first(): return ", ""], ["def second(): return ", ""]])
        self.write("src/state.py", "def first(): return schemaVersion = 1\ndef first(): return schemaVersion = 1\n")
        errors, _ = guard.declaration_errors(policy, guard.GitView(self.root).read)
        self.assertEqual({"VERSION_OWNER_UNKNOWN", "VERSION_DECLARATION_MISSING"}, {e["code"] for e in errors})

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
