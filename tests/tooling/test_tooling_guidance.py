"""Verify tooling diagnostics and structured CLI output."""
import json
import os
import re
from pathlib import Path
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest

ROOT = Path(__file__).resolve().parents[2]
NODE = shutil.which("node")
FIELDS = ("原因", "禁止绕过", "替代方案", "复验命令")


class ToolingGuidanceTests(unittest.TestCase):
    def run_tool(self, *args, env=None, status=1):
        result = subprocess.run(args, cwd=ROOT, env=env, capture_output=True,
                                encoding="utf-8", errors="replace")
        self.assertEqual(result.returncode, status, result.stdout + result.stderr)
        return result

    def assert_guidance(self, diagnostic, *details):
        for field in (*FIELDS, *details):
            self.assertIn(field, diagnostic)

    def test_doc_rule_table_matches_registered_guides(self):
        document = (ROOT / "docs/development/coding-standards.md").read_text(encoding="utf-8")
        table = document.split("| Lint Rule ID |", 1)[1].split("\n\n", 1)[0]
        documented = re.findall(r"(?m)^\| \x60([A-Z0-9_]+)\x60 \|", table)
        sys.path.insert(0, str(ROOT / "tooling"))
        try:
            from source_lint import GUIDES
        finally:
            sys.path.pop(0)
        self.assertCountEqual(documented, GUIDES.keys())

    def test_codegen_check_rejects_mutation_mode(self):
        result = self.run_tool(sys.executable, "-X", "utf8", "-B", "tooling/contract_codegen.py",
                               "--check", "--shapes-only")
        self.assertEqual(result.stdout, "")
        self.assert_guidance(result.stderr, "Check cannot mutate", "contracts/sdk-exports.json",
                             "python -B tooling/contract_codegen.py", "*.g.cs", "*.generated.ts")

    def test_web_build_lock_check_reports_dependency_drift(self):
        with TemporaryDirectory() as temporary:
            root = Path(temporary)
            tooling = root / "tooling"
            tooling.mkdir()
            script = tooling / "web_build.py"
            shutil.copyfile(ROOT / "tooling/web_build.py", script)
            web = root / "apps/web"
            web.mkdir(parents=True)
            package = dict(name="example", version="1.0.0", dependencies={"vue": "3.5.0"}, devDependencies={})
            locked = {**package, "dependencies": {"vue": "3.4.0"}}
            (web / "package.json").write_text(json.dumps(package), encoding="utf-8")
            (web / "package-lock.json").write_text(
                json.dumps(dict(lockfileVersion=3, packages={"": locked}, **locked)), encoding="utf-8")
            result = self.run_tool(sys.executable, "-B", script, "--check-lock",
                                   env={**os.environ, "PYTHONPATH": str(ROOT / "tooling")})
        self.assertEqual(result.stdout, "")
        self.assert_guidance(result.stderr, "Web dependency pins differ", "--update-lock", "--check-lock")

    @unittest.skipUnless(NODE, "Node is required for frontend tooling")
    def test_sdk_surface_preserves_usage_and_compiler_failure_codes(self):
        script = ROOT / "tooling/sdk_frontend_surface.mjs"
        result = self.run_tool(NODE, script)
        self.assertEqual(result.stdout, "")
        self.assert_guidance(result.stderr, "usage: sdk_frontend_surface", "sdk_refresh.py")
        with TemporaryDirectory() as temporary:
            compiler = Path(temporary) / "typescript.cjs"
            compiler.write_text("exports.version = '0.0.0';\n", encoding="utf-8")
            result = self.run_tool(NODE, script, compiler, temporary, "--verify", compiler.with_suffix(".json"))
        self.assert_guidance(result.stderr, "sdk_surface_compiler_version_unbound", "--verify")

    @unittest.skipUnless(NODE, "Node is required for frontend tooling")
    def test_theme_rules_keep_json_and_allow_only_scoped_colors(self):
        with TemporaryDirectory() as temporary:
            root = Path(temporary)
            src = root / "apps/web/src"

            def put(name, value):
                target = src / name
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_text(value, encoding="utf-8")

            for page in ("AdapterEditorPanel", "BindingTaskPlan", "TaskCards", "TaskSummary", "SettingsPage"):
                put(f"pages/{page}.vue", "<style>.x { color: var(--nx-color-text); }</style>")
            put("components/ScriptLogPanel.vue", "")
            put("styles/theme.css", ":root { --nx-color-text: #345678; }")
            put("components/ImageGallery.vue", "<style>.image { background: #071321dd; color: #fff; }</style>")
            put("pages/HistoryImagePreview.vue", "<style>.image { background: rgba(0, 0, 0, .78); }</style>")
            clean = ("#fade:hover { color: var(--nx-color-text); } "
                     ".icon { background-image: url('#fff'); content: '#abc'; }")
            put("component.css", clean)
            args = (NODE, ROOT / "tooling/frontend_theme.mjs", "--root", root)
            result = self.run_tool(*args, status=0)
            self.assertEqual(json.loads(result.stdout), dict(status="PASS", consumers=6, errors=[]))
            self.assertEqual(result.stderr, "")

            put("component.css", clean + "\n.bad { border: 1px solid #f80; box-shadow: 0 0 2px rgb(10 20 30); }")
            put("invalid.vue", '<template><p style="background:#071321dd" /></template>\n'
                "<script>const ignored = '#abc'</script>\n<style>.bad { color: hsl(15 40% 50%) }</style>")
            put("pages/SettingsPage.vue", "<style>.x { color: var(--undefined-token); }</style>")
            result = self.run_tool(*args)
            report = json.loads(result.stdout)
            self.assertEqual(report["status"], "FAIL")
            self.assertEqual(report["consumers"], 6)
            self.assertEqual(report["errors"][0]["token"], "--undefined-token")
            findings = [(item["line"], item["color"]) for item in report["errors"][1:]
                        if item["rule"] == "FE_NO_RAW_COLOR"]
            self.assertCountEqual(findings, [(2, "#f80"), (2, "rgb("), (1, "#071321dd"), (3, "hsl(")])
            self.assert_guidance(result.stderr, "FE_NO_RAW_COLOR", "--nx-*", "--undefined-token")

    @unittest.skipUnless(NODE, "Node is required for frontend tooling")
    def test_web_contract_failure_preserves_report_and_exit_code(self):
        script = ROOT / "tooling/web_contracts.mjs"
        result = self.run_tool(NODE, script)
        self.assertEqual(result.stdout, "")
        self.assert_guidance(result.stderr, "Pass disjoint absolute", "--suite")
        with TemporaryDirectory() as temporary:
            work = Path(temporary)
            root, modules, output = (work / name for name in ("source", "modules", "report"))
            suites = root / "tests/frontend"
            suites.mkdir(parents=True)
            modules.mkdir()
            (suites / "broken.test.cjs").write_text(
                "require('node:test')('contract', () => { throw Error('contract mismatch'); });\n", encoding="utf-8")
            result = self.run_tool(NODE, script, "--root", root, "--modules", modules, "--output", output,
                                   "--suite", "broken")
            self.assert_guidance(result.stderr, "Node contract incomplete", "--suite broken")
            report = json.loads(result.stdout)
            self.assertEqual(report["status"], "FAIL")
            self.assertEqual(report["suites"], ["broken"])
            receipt = json.loads((output / "receipt.json").read_bytes())
            self.assertEqual(receipt["errors"], report["errors"])
            self.assertEqual(receipt["responsibilities"]["test"], {"broken": "FAIL"})
