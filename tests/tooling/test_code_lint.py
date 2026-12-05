"""Exercise the shared lint entry points with real source and compiled tooling."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
BUILD = Path(os.environ.get("NEXUS_TEST_BUILD_ROOT", str(ROOT / "build")))
MODULES = Path(os.environ.get("NEXUS_LINT_MODULES", str(BUILD / "web-workspace/apps/web/node_modules")))
BOUNDARIES = BUILD / "build/bin/NexusPipeline.Boundaries/release/NexusPipeline.Boundaries.dll"


def require_input(path):
    def prepare(source_root):
        if not path.is_file():
            raise FileNotFoundError(path)
        return {"path": str(path)}

    return prepare


class CodeLintTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.work = Path(temporary.name)
        self.root = self.work / "repo"
        self.root.mkdir()

    def put(self, path, source):
        file = self.root / path
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_bytes(source.encode())
        return file

    def run_lint(self, launcher, *args, data=None, exit_code=0):
        result = subprocess.run([*launcher, "--root", str(self.root), *args], input=data, capture_output=True,
                                env={**os.environ, "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH": "false"}, check=False)
        self.assertEqual(result.returncode, exit_code, (result.stdout.decode(), result.stderr.decode()))
        report = json.loads(result.stdout)
        self.assertEqual(report["status"], "FAIL" if exit_code else "PASS")
        return report

    def python(self, *args, **kwargs):
        return self.run_lint([sys.executable, "-B", str(ROOT / "tooling/code_lint.py"), "--repo", "host", "--json"],
                             *args, **kwargs)

    def frontend(self, modules, *args, **kwargs):
        node = shutil.which("node")
        self.assertIsNotNone(node)
        return self.run_lint([node, str(ROOT / "tooling/frontend_lint.mjs"), "--modules", str(modules)],
                             *args, **kwargs)

    def roslyn(self, mode, *args, **kwargs):
        dotnet = shutil.which("dotnet")
        self.assertIsNotNone(dotnet)
        self.assertTrue(BOUNDARIES.is_file(), BOUNDARIES)
        return self.run_lint([dotnet, str(BOUNDARIES), mode, "--repo", "host"], *args, **kwargs)

    def test_python_baseline_tracks_debt_by_symbol(self):
        path = "tooling/settings.py"
        baseline = str(self.work / "baseline.json")
        self.put(path, "class Settings:\n    def old(self, value=1):\n        return value\n")
        self.python("--update-baseline", baseline)
        self.python("--baseline", baseline)
        self.put(path, "class Settings:\n    def new(self, value=1):\n        return value\n")
        report = self.python("--baseline", baseline, exit_code=1)
        self.assertEqual(report["errors"][0]["symbol"], "Settings.new")
        self.assertIn("actual 1 > baseline 0", report["errors"][0]["message"])
        self.put(path, "class Settings:\n    def old(self, value):\n        return value\n")
        report = self.python("--baseline", baseline)
        self.assertEqual(report["staleBaselineCount"], 1)

    def test_frontend_baseline_tracks_nested_declarations(self):
        path = "apps/web/src/settings.ts"
        baseline = str(self.work / "baseline.json")
        args = ("--repo", "host")
        nested = "(value: number) => { if (value) { if (value) { if (value) { if (value) { if (value) return value; } } } } }"
        self.put(path, f"function outer() {{ const old = {nested}; }}\n")
        self.frontend(MODULES, *args, "--update-baseline", baseline)
        self.frontend(MODULES, *args, "--baseline", baseline)
        self.put(path, f"function outer() {{ const recent = {nested}; }}\n")
        report = self.frontend(MODULES, *args, "--baseline", baseline, exit_code=1)
        self.assertEqual(report["errors"][0]["symbol"], "outer > recent")
        self.put(path, "function outer() { const old = (value) => value; }\n")
        report = self.frontend(MODULES, *args, "--baseline", baseline)
        self.assertEqual(report["staleBaselineCount"], 1)
        self.put(path, "function outer() { const old = (value = 1) => value; }\n")
        report = self.frontend(MODULES, *args, "--update-baseline", baseline, exit_code=1)
        self.assertEqual([row["rule"] for row in report["errors"]], ["LLM_NO_DEFAULT_PARAMETERS"])
        self.assertEqual(report["debt"], [])

    def test_roslyn_rejects_schema_on_migrated_platform_paths(self):
        self.put("src/platform/Serialization/ContractReader.cs",
                 "namespace Nexus; sealed class ContractReader { internal void Read() {} }\n")
        self.put("src/platform/Configuration/FrozenPlan.cs", """namespace Nexus;
sealed class FrozenPlan {
    void Read(ContractReader contracts) => contracts.Read();
}
""")
        self.put("src/platform/Extensions/ExternalInput.cs", """namespace Nexus;
sealed class ExternalInput {
    void Read(ContractReader contracts) {
        // lint-allow: PERF_NO_RUNTIME_JSON_SCHEMA - Validate an untrusted extension package at admission.
        contracts.Read();
    }
}
""")
        report = self.roslyn("--lint-semantic", exit_code=1)
        self.assertEqual([(row["rule"], row["path"]) for row in report["errors"]],
                         [("PERF_NO_RUNTIME_JSON_SCHEMA", "src/platform/Configuration/FrozenPlan.cs")])
        self.assertEqual(report["debt"], [])

    def test_roslyn_baseline_preserves_engine_partitions(self):
        baseline = str(self.work / "baseline.json")
        path = "src/platform/Execution/Runtime/Rules.cs"
        source = ("using System.Security.Cryptography;\n"
                  "namespace Nexus; class Rules {\n"
                  "    byte[] Old(byte[] value, int mode) {\n"
                  "        if (mode > 0) { if (mode > 1) { if (mode > 2) { if (mode > 3) {\n"
                  "            if (mode > 4) return SHA256.HashData(value);\n"
                  "        } } } }\n"
                  "        return value;\n"
                  "    }\n"
                  "}\n")
        self.put(path, source)
        self.roslyn("--lint-syntax", "--update-baseline", baseline)
        report = self.roslyn("--lint-semantic", "--update-baseline", baseline, exit_code=1)
        self.assertEqual([row["rule"] for row in report["errors"]], ["PERF_SHA256_HOT_PATH_GUARD"])
        before = Path(baseline).read_bytes()
        self.assertTrue(before.startswith(b"{\n"))
        self.assertNotIn(b"\r", before)
        self.roslyn("--lint-syntax", "--baseline", baseline)
        self.roslyn("--lint-semantic", "--baseline", baseline, exit_code=1)
        self.put(path, source.replace("Old(", "Recent("))
        for mode in ("--lint-syntax", "--lint-semantic"):
            report = self.roslyn(mode, "--baseline", baseline, exit_code=1)
            self.assertEqual(report["errors"][0]["symbol"], "Nexus.Rules.Recent")
        self.put(path, "namespace Nexus; class Rules { byte[] Old(byte[] value, int mode) => value; }\n")
        for mode, stale in (("--lint-syntax", 1), ("--lint-semantic", 0)):
            report = self.roslyn(mode, "--baseline", baseline)
            self.assertEqual(report["staleBaselineCount"], stale)
        self.assertEqual(Path(baseline).read_bytes(), before)
        self.put(path, "namespace Nexus; class Rules { byte[] Old(byte[] value, int mode = 1) => value; }\n")
        report = self.roslyn("--lint-syntax", "--update-baseline", baseline, exit_code=1)
        self.assertEqual([row["rule"] for row in report["errors"]], ["LLM_NO_DEFAULT_PARAMETERS"])
        self.assertEqual(report["debt"], [])

    def test_index_blob_is_independent_of_disk(self):
        self.put("tooling/example.py", "value = 1\n")
        path = ("--stdin-path", "tooling/example.py")
        report = self.python(*path, data=b"value =\n", exit_code=1)
        self.assertEqual(report["files"], 1)
        self.assertEqual(report["errors"][0]["rule"], "PYTHON_SYNTAX")
        self.put("tooling/example.py", "value =\n")
        self.put("tooling/other.py", "value =\n")
        report = self.python(*path, data=b"value = 1\n")
        self.assertEqual(report["files"], 1)
        self.assertEqual(report["errors"], [])
        report = self.python(*path, data=b"value = 1\r\n", exit_code=1)
        self.assertEqual(report["errors"][0]["rule"], "TEXT_FORMAT")

    def test_python_hard_rules_allowances_and_strict_debt(self):
        self.put("tooling/settings.py", "def load(value=1):\n    return value\n")
        self.put("tooling/handler.py", 'note = "# ------"\ntry:\n    raise ValueError()\n'
                 'except:  # lint-allow: LLM_NO_SILENT_CATCH - process boundary\n    pass\n')
        self.put("obj/ignored.py", "this is not Python syntax @\n")
        self.put("src/Large.g.cs", "// generated\n" * 801)
        report = self.python()
        self.assertEqual(report["errors"], [])
        self.assertIn("LLM_NO_DEFAULT_PARAMETERS", {row["rule"] for row in report["debt"]})
        self.python("--strict-debt", exit_code=1)
        self.put("tooling/handler.py", "try:\n    raise ValueError()\nexcept:  # lint-allow: INVALID\n    pass\n# ======\n"
                 "import sys  # noqa: F401\nimport os  # noqa: F401 -- preload fixture\n")
        self.put("src/large.ts", "let value;\n" * 801)
        self.put("tests/project.csproj", '<Project><ItemGroup><PackageReference Include="Moq" /></ItemGroup></Project>\n')
        report = self.python(exit_code=1)
        self.assertEqual({row["rule"] for row in report["errors"]}, {
            "LLM_NO_SILENT_CATCH", "LINT_UNJUSTIFIED_SUPPRESSION", "LLM_NO_NOISE_COMMENTS",
            "LLM_MAX_FILE_LINES", "TEST_NO_MOCK_FRAMEWORKS",
        })
        self.assertEqual([row["line"] for row in report["errors"] if row["rule"] == "LINT_UNJUSTIFIED_SUPPRESSION"], [3, 6])

    def test_plugins_frontend_without_vue(self):
        typescript = MODULES / "typescript"
        self.assertEqual(json.loads((typescript / "package.json").read_bytes())["version"], "5.9.3")
        modules = self.work / "node_modules"
        shutil.copytree(typescript, modules / "typescript")
        self.put("adapter-runtime/strict-jsonc.js", "while (true) { text.charAt(i++); }\n")
        self.put("plugins/specialized/demo/adapter/index.js",
                 "function poll() { if (document.hidden) return; setTimeout(poll, 100); }\n"
                 "function update() { setTimeout(() => update(), 100); }\n"
                 "setInterval(update, 100);\ntry { update(); } catch {}\n")
        report = self.frontend(modules, "--repo", "plugins", exit_code=1)
        self.assertEqual(report["files"], 2)
        self.assertEqual(report["debt"], [])
        self.assertEqual([(row["rule"], row["line"]) for row in report["errors"]],
                         [("PERF_NO_FRONTEND_POLLING", 2), ("PERF_NO_FRONTEND_POLLING", 3),
                          ("LLM_NO_SILENT_CATCH", 4)])
        self.put("plugins/specialized/demo/adapter/other.js", "while (true) { text.charCodeAt(i++); }\n")
        self.put("tests/probe.test.js", "import sinon from 'sinon';\nvi.mock('module');\n")
        report = self.frontend(modules, "--repo", "plugins", exit_code=1)
        self.assertEqual({row["rule"] for row in report["errors"]},
                         {"PERF_NO_FRONTEND_POLLING", "PERF_NO_JINT_CHAR_JSON_SCAN", "TEST_NO_MOCK_FRAMEWORKS",
                          "LLM_NO_SILENT_CATCH"})

    def test_vue_reports_sfc_line_numbers(self):
        self.put("apps/web/src/example.vue", "<template><div /></template>\n\n<script setup lang=\"ts\">\n"
                 "// @ts-expect-error fixture expects a type diagnostic\nsetInterval(() => {}, 10);\n"
                 "// lint-allow: PERF_NO_FRONTEND_POLLING - isolated fixture\nsetInterval(() => {}, 10);\n"
                 "// @ts-ignore\nrun();\n</script>\n")
        report = self.frontend(MODULES, "--repo", "host", "--include", "apps/web", exit_code=1)
        self.assertEqual(report["debt"], [])
        self.assertCountEqual([(row["rule"], row["line"]) for row in report["errors"]],
                              [("PERF_NO_FRONTEND_POLLING", 5), ("LINT_UNJUSTIFIED_SUPPRESSION", 8)])

    def test_roslyn_syntax_recognizes_context_and_justifications(self):
        self.put("src/platform/Rules.cs", """using System;
class Rules {
    void Probe() {
        try { Work(); } catch (System.IO.FileNotFoundException) {}
        // lint-allow: PERF_NO_WRITETHROUGH_OR_FSYNC - durable fixture
        stream.Flush(flushToDisk: true);
        JsonElement.DeepEquals(root, JsonSerializer.SerializeToElement(expected));
        JsonElement.DeepEquals(root, JsonSerializer.SerializeToElement(converted));
        while (true) { Task.Delay(Timeout.InfiniteTimeSpan); Task.Delay(TimeSpan.FromMilliseconds(10)); }
        JsonElement.DeepEquals(JsonSerializer.SerializeToElement(current), JsonSerializer.SerializeToElement(expected));
    }
}
""")
        report = self.roslyn("--lint-syntax", exit_code=1)
        self.assertEqual(report["debt"], [])
        self.assertEqual({(row["rule"], row["line"]) for row in report["errors"]},
                         {("PERF_NO_ROUNDTRIP_DEEP_EQUALS", 8), ("PERF_NO_BUSY_POLLING", 9)})
        self.roslyn("--lint-syntax", "--strict-debt", exit_code=1)
        self.put("apps/host/Probe.cs", """#pragma warning disable CS0168
#region noise
class Probe {
    string Sql = "SELECT ROW_NUMBER () OVER (ORDER BY Id) FROM Items";
    string Journal = "PRAGMA main.journal_mode = PERSIST";
}
#endregion
""")
        report = self.roslyn("--lint-syntax", exit_code=1)
        self.assertEqual({row["rule"] for row in report["errors"]}, {
            "LINT_UNJUSTIFIED_SUPPRESSION", "LLM_NO_NOISE_COMMENTS",
            "PERF_NO_HOT_REGISTRY_OR_FULL_SCAN", "PERF_NO_SQLITE_UNSAFE_PRAGMA",
            "PERF_NO_ROUNDTRIP_DEEP_EQUALS", "PERF_NO_BUSY_POLLING",
        })
        self.put("src/platform/Durability.cs", """class Durability {
    void Write(System.IO.FileStream stream) { stream.Flush(true); }
}
""")
        report = self.roslyn("--lint-syntax", exit_code=1)
        self.assertEqual([row["rule"] for row in report["errors"] if row["path"] == "src/platform/Durability.cs"],
                         ["PERF_NO_WRITETHROUGH_OR_FSYNC"])

    def test_roslyn_quick_wins_are_errors_and_allow_local_justification(self):
        path = "src/platform/Storage/Sqlite/DatabaseConnections.cs"
        sql = '        Run("PRAGMA synchronous=FULL;");'
        source = """using System.Threading;
/// <summary>Internal type.</summary>
class DatabaseConnections {
    void SetDurability() {
        var gate = new Mutex(false, "installer");
        try { Work(); } catch {}
""" + sql + "\n    }\n}\n"
        self.put(path, source)
        report = self.roslyn("--lint-syntax", exit_code=1)
        self.assertEqual(report["debt"], [])
        self.assertEqual({row["rule"] for row in report["errors"]}, {
            "LLM_NO_INTERNAL_XML_DOC", "PERF_NO_NAMED_MUTEX", "LLM_NO_SILENT_CATCH",
            "PERF_NO_SQLITE_UNSAFE_PRAGMA",
        })
        self.put(path, source.replace(sql, "        // lint-allow: PERF_NO_SQLITE_UNSAFE_PRAGMA - critical fixture\n" + sql))
        report = self.roslyn("--lint-syntax", exit_code=1)
        self.assertEqual({row["rule"] for row in report["errors"]},
                         {"LLM_NO_INTERNAL_XML_DOC", "PERF_NO_NAMED_MUTEX", "LLM_NO_SILENT_CATCH"})

    def test_roslyn_semantic_resolves_crypto_and_counts_unresolved_types(self):
        self.put("src/platform/Execution/Runtime/Probe.cs", """using System.Security.Cryptography;
class Probe {
    byte[] Read(byte[] input) => SHA256.HashData(input);
    MissingReference Dependency() => throw new System.NotImplementedException();
}
""")
        self.put("src/platform/Execution/Media/Probe.cs", """using System.Security.Cryptography;
static class ContractSchemas { public static void Read() {} }
class MediaProbe {
    void Read(byte[] input) { CryptographicOperations.ZeroMemory(input); ContractSchemas.Read(); }
}
""")
        report = self.roslyn("--lint-semantic", exit_code=1)
        self.assertEqual(report["analyzedFiles"], 2)
        self.assertGreater(report["semanticErrors"], 0)
        self.assertGreater(report["unresolvedReferenceCount"], 0)
        self.assertEqual(report["debt"], [])
        self.assertCountEqual([row["rule"] for row in report["errors"]], [
            "PERF_SHA256_HOT_PATH_GUARD", "PERF_ZEROMEMORY_PROVEN_NONSECRET", "PERF_NO_RUNTIME_JSON_SCHEMA",
        ])


for method, required in (
    (CodeLintTests.test_frontend_baseline_tracks_nested_declarations, MODULES / "typescript/package.json"),
    (CodeLintTests.test_roslyn_baseline_preserves_engine_partitions, BOUNDARIES),
    (CodeLintTests.test_roslyn_rejects_schema_on_migrated_platform_paths, BOUNDARIES),
    (CodeLintTests.test_plugins_frontend_without_vue, MODULES / "typescript/package.json"),
    (CodeLintTests.test_vue_reports_sfc_line_numbers, MODULES / "@vue/compiler-sfc/package.json"),
    (CodeLintTests.test_roslyn_syntax_recognizes_context_and_justifications, BOUNDARIES),
    (CodeLintTests.test_roslyn_semantic_resolves_crypto_and_counts_unresolved_types, BOUNDARIES),
):
    if not required.is_file():
        method.prepare_inputs = require_input(required)
