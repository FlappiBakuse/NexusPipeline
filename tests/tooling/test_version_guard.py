"""Exercise declared version changes through the same CLI used by Git and CI."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
TOOL = ROOT / "tooling/version_guard.py"
POLICY = "tooling/version-policy.json"


class VersionGuardTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory(dir=os.environ.get("NEXUS_TEST_ROOT"))
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        policy = json.loads((ROOT / POLICY).read_bytes())
        self.git("init", "-q")
        for key in ("name", "email"):
            self.git("config", "user." + key, "version-fixture@example.test")
        paths = {POLICY, "tooling/version_guard.py", ".github/workflows/ci.yml",
                 *(item["path"] for item in policy["anchors"]), *policy.get("extensionManifests", [])}
        for path in paths:
            self.write(path, (ROOT / path).read_bytes())
        self.git("add", "-A")
        self.base = self.commit()
        self.git("update-ref", "HEAD", self.base)
        self.policy = policy

    def git(self, *args):
        return subprocess.check_output(["git", *args], cwd=self.root, stderr=subprocess.PIPE, text=True).strip()

    def commit(self, *parents):
        return self.git("commit-tree", self.git("write-tree"), *[arg for parent in parents for arg in ("-p", parent)],
                        "-m", "Fixture source")

    def write(self, name, data):
        path = self.root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)

    def guard(self, mode, *args, success):
        process = subprocess.run([sys.executable, "-B", str(TOOL), "--root", str(self.root), "--mode", mode,
                                  "--json", *args], capture_output=True, encoding="utf-8")
        self.assertEqual(0 if success else 1, process.returncode, process.stderr)
        return json.loads(process.stdout)

    def assert_version_rejected(self, mode, name, path, *args):
        findings = self.guard(mode, *args, success=False)
        self.assertIn((name, path, "VERSION_CHANGE_REQUIRES_APPROVAL"),
                      [(item["id"], item["path"], item["code"]) for item in findings])

    def test_ordinary_changes_pass_in_all_views(self):
        self.write("tooling/ordinary.py", b"def ordinary():\n    return 1\n")
        self.guard("working-tree", success=True)
        self.git("add", "tooling/ordinary.py")
        self.guard("staged", success=True)
        head = self.commit(self.base)
        self.guard("ci", "--base", self.base, "--head", head, "--target", head, success=True)

    def test_unauthorized_product_and_sdk_changes_fail_in_each_view(self):
        cases = (("product", "apps/web/package.json", "version"), ("sdk", "sdk/frontend/package.json", "version"))
        if "package" in self.policy["versions"]:
            manifest = self.policy["extensionManifests"][0]
            cases = (("package", manifest, "packageVersion"), ("minHost", manifest, "minHostVersion"),
                     ("sdk", "contracts/sdk-source-lock.json", "sdkVersion"))
        for name, path, key in cases:
            with self.subTest(version=name):
                original = (self.root / path).read_bytes()
                changed = json.loads(original)
                changed[key] = "99.0.0"
                self.write(path, json.dumps(changed).encode())
                self.assert_version_rejected("working-tree", name, path)
                self.guard("staged", success=True)
                self.git("add", path)
                self.write(path, original)
                self.guard("working-tree", success=True)
                self.assert_version_rejected("staged", name, path)
                head = self.commit(self.base)
                self.assert_version_rejected("ci", name, path, "--base", self.base, "--head", head)
                self.git("add", path)

    def test_changing_policy_and_engine_requires_ci_authorization(self):
        for path in (POLICY, "tooling/version_guard.py"):
            self.write(path, (self.root / path).read_bytes() + b"\n")
        self.guard("working-tree", success=False)
        self.git("add", "-A")
        head = self.commit(self.base)
        args = ("--base", self.base, "--head", head, "--target", head)
        findings = self.guard("ci", *args, success=False)
        self.assertEqual({POLICY, "tooling/version_guard.py"}, {item["path"] for item in findings})
        with tempfile.TemporaryDirectory(dir=self.root.parent) as directory:
            ticket = Path(directory) / "approval.json"
            ticket.write_text(json.dumps(dict(repository=self.policy["repository"], base=self.base, head=head,
                target=head, paths=[POLICY, "tooling/version_guard.py"], approver="maintainer", reason="reviewed")),
                encoding="utf-8")
            self.guard("ci", *args, "--approval", str(ticket), success=True)

    def test_source_lint_flags_performance_rules_and_text_format(self):
        path = "src/platform/fixture.cs"
        args = [sys.executable, "-B", str(ROOT / "tooling/source_lint.py"), "--stdin-path", path]
        result = subprocess.run(args, input=b"Thread.Sleep(25);\r\n", capture_output=True)
        self.assertEqual(1, result.returncode)
        self.assertIn(b"PERF_NO_BUSY_POLLING", result.stdout)
        self.assertIn(b"expected UTF-8 without BOM, LF, no NUL", result.stdout)
        result = subprocess.run(args, input=b"// lint-allow: PERF_NO_BUSY_POLLING - bounded retry\nThread.Sleep(25);\n")
        self.assertEqual(0, result.returncode)
