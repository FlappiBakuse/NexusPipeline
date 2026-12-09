import contextlib
import copy
from io import StringIO
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tooling"))
import source_lint as lint


class SourceLintTests(unittest.TestCase):
    def setUp(self):
        self.policy = json.loads((ROOT / lint.POLICY).read_bytes())
        self.path = "src/platform/Example.cs"

    def scan(self, source, path=None, generated=(), policy=None):
        return "\n".join(lint.scan(path or self.path, source.encode(), policy or self.policy,
                                   generated, lint.Counter()))

    def test_tier_zero(self):
        schema = self.policy["sqliteSchemaPath"]
        allowed_table = "CREATE TABLE existing (id INTEGER);\n"
        cases = [
            (lint.ARCHETYPES, "apps/web/src/SCHEMAS.GENERATED.TS", "\n"),
            (lint.BUDGET, "src/code.generated.ts", "\n" * 801),
            (lint.TABLES, schema, allowed_table * 57),
            (lint.TABLES, "src/second.sql", allowed_table),
            (lint.TABLES, "src/virtual.sql", "CREATE VIRTUAL TABLE fts USING fts5(body);\n"),
            (lint.TABLES, self.path, 'var sql = "CREATE TEMP TABLE test (id INT)";\n'),
            (lint.TREE, "src/platform/Configuration/Sub.cs", "VerifyTree\n (tree);\n"),
            (lint.ROUNDTRIP, self.path, "JsonSerializer\n.Serialize(Build(a, b))\n != before;\n"),
            (lint.ROUNDTRIP, self.path, "before == JsonSerializer.Serialize(value);\n"),
            (lint.ROUNDTRIP, self.path, "Equals(JsonSerializer.Serialize(value), before);\n"),
            (lint.ROUNDTRIP, self.path, "before.Equals(\nJsonSerializer.Serialize(value));\n"),
            (lint.ROUNDTRIP, self.path, "JsonDocument.Parse(\nJsonSerializer.Serialize(value));\n"),
            (lint.FLUSH, self.path, '[DllImport("kernel32", EntryPoint = "FlushFileBuffers")]\n'),
            (lint.POLL, "apps/web/src/tick.ts", "setInterval\n(tick, 100);\n"),
            (lint.POLL, "plugins/managed/a/ui/tick.vue", "setInterval(tick, 100);\n"),
            (lint.SCHEMA, self.path, "JsonSchema\n.FromText(text);\n"),
            (lint.SCHEMA, "src/project.csproj",
             '<Project xmlns="urn:msbuild"><ItemGroup><PackageReference Include="FluentValidation" /></ItemGroup></Project>\n'),
            (lint.SCHEMA, "apps/web/package.json", '{"optionalDependencies":{"zod":"1"}}\n'),
            (lint.HOT, self.path, 'var sql = "PRAGMA main.integrity_check";\n'),
            (lint.HANDLE, self.path, '[DllImport("kernel32", EntryPoint = "GetFileInformationByHandleEx")]\n'),
            (lint.HANDLE, "src/platform/Media/Probe.cs", "PhysicalObjectIdentity.Read(handle);\n"),
        ]
        for rule, path, source in cases:
            with self.subTest(rule=rule, path=path):
                self.assertIn(f"[{rule}]", self.scan(source, path, {"apps/web/src/SCHEMAS.GENERATED.TS"}))
        self.assertEqual("", self.scan(allowed_table * 56, schema))
        self.assertEqual("", self.scan("-- CREATE TABLE example (id INT);\n", "src/second.sql"))
        plugins = {**self.policy, "banPhysicalIdentity": True}
        self.assertIn(f"[{lint.HANDLE}]", self.scan("PhysicalObjectIdentity.Read(handle);\n", policy=plugins))

    def test_comments_strings_and_allowed_source(self):
        self.assertEqual("", self.scan("JsonNode.DeepEquals(before, after);\n"))
        self.assertEqual("", self.scan("PhysicalObjectIdentity.Read(handle);\n",
                                       "src/platform/Execution/Media/FileLogTailer.cs"))
        self.assertEqual("", self.scan("catch (OperationCanceledException) when (token.IsCancellationRequested) { }\n"))
        self.assertEqual("", self.scan('var url = "https://example.test/Thread.Sleep(10)";\n'))
        self.assertIn(f"[{lint.SLEEP}]", self.scan('Log("https://example.test"); Thread.Sleep(10);\n'))
        self.assertIn(f"[{lint.CATCH}]", self.scan("catch (Exception error) { /* ignored */ }\n"))
        self.assertIn(f"[{lint.CATCH}]", self.scan("catch (Exception) when (true) { }\n"))
        self.assertEqual("", self.scan('var text = @"lint-allow: DEF_BAD - quoted ""documentation""";\n'))
        self.assertEqual("", self.scan('var text = @$"lint-allow: DEF_BAD - ""{x}""\nThread.Sleep(1);";\n'))
        self.assertEqual("", self.scan("plain text\n", "docs/sql"))
        self.assertEqual("", self.scan('var text = """\n// lint-allow: DEF_BAD - raw string\n""";\n'))
        self.assertEqual("", self.scan('{"devDependencies":{"ajv":"1"}}\n', "apps/web/package.json"))
        self.assertEqual("", self.scan("x\n" * 1158, "sdk/frontend/src/ui-elements.generated.ts",
                                       {"sdk/frontend/src/ui-elements.generated.ts"}))

    def test_directive_scope_and_single_binding(self):
        single = f"// lint-allow: {lint.SLEEP} - bounded retry\nThread.Sleep(25);\n"
        self.assertEqual("", self.scan(single))
        error = self.scan(single.replace("Thread.Sleep(25);", "Thread.Sleep(25); Thread.Sleep(50);"))
        self.assertEqual(1, error.count(f"[{lint.SLEEP}]"))
        duplicate = single.replace(" - bounded retry", f" - retry; lint-allow: {lint.SLEEP} - duplicate")
        self.assertIn(f"[{lint.LOCK}]", self.scan(duplicate))
        self.assertIn("替代方案", error)
        self.assertIn("必须立即停止并向用户", error)
        self.assertIn("取得明确授权", error)
        invalid = self.scan(f"// lint-allow: {lint.TREE} - invalid\nVerifyTree(tree);\n",
                            "src/platform/Configuration/Probe.cs")
        self.assertIn(f"[{lint.LOCK}]", invalid)
        self.assertIn(f"[{lint.TREE}]", invalid)
        self.assertIn(f"[{lint.LOCK}]", self.scan("// lint-allow: UNKNOWN - invalid\n"))
        self.assertIn(f"[{lint.FLUSH}]", self.scan(f"// lint-allow: {lint.FLUSH} - wrong path\nfile.Flush(true);\n"))
        self.assertEqual("", self.scan(f"// lint-allow: {lint.FLUSH} - backup durability\nfile.Flush(true);\n",
                                       "src/platform/Storage/Files/Example.cs"))
        timer = f"// lint-allow: {lint.POLL} - serial desktop observation\n"
        self.assertEqual("", self.scan(timer + "setTimeout(tick, 100);\n", "apps/desktop/tick.cjs"))
        self.assertIn(f"[{lint.POLL}]", self.scan(timer + "setInterval(tick, 100);\n", "apps/desktop/tick.cjs"))
        self.assertIn(f"[{lint.SHA}]", self.scan("SHA256.HashData(bytes);\n",
                                              "src/platform/Settings/ConfigFingerprint.cs"))
        sha_bypass = self.scan(f"// lint-allow: {lint.SHA} - bypass\nSHA256.HashData(bytes);\n",
                               "src/platform/Configuration/ConfigFingerprint.cs")
        self.assertIn(f"[{lint.LOCK}]", sha_bypass)
        self.assertIn(f"[{lint.SHA}]", sha_bypass)

    def test_index_uses_staged_policy_sources_and_paths(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            env = {key: value for key, value in os.environ.items() if key != "GIT_INDEX_FILE"}

            def git(*args):
                subprocess.run(["git", *args], cwd=root, env=env, check=True, stdout=subprocess.DEVNULL)

            def write(path, data):
                target = root / path
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(data.encode())

            git("init", "--quiet")
            path = "src/Example.cs"
            allow = f"// lint-allow: {lint.SLEEP} - bounded retry\nThread.Sleep(25);\n"
            policy = copy.deepcopy(self.policy)
            policy["maxLintAllows"] = 1
            policy["maxLintAllowsByRule"][lint.SLEEP] = 1
            write(lint.POLICY, json.dumps(policy) + "\n")
            write(path, allow)
            git("add", ".")
            write(path, "Thread.Sleep(50);\n")

            def index():
                output = StringIO()
                with contextlib.redirect_stdout(output):
                    status = lint.check_index(root)
                return status, output.getvalue()

            self.assertEqual(0, index()[0])
            policy["maxLintAllows"] = 0
            policy["maxLintAllowsByRule"][lint.SLEEP] = 0
            write(lint.POLICY, json.dumps(policy) + "\n")
            self.assertEqual(0, index()[0])
            git("add", lint.POLICY)
            status, output = index()
            self.assertEqual(1, status)
            self.assertIn(f"{lint.SLEEP}: 1 > 0", output)
            self.assertIn("total: 1 > 0", output)
            (root / path).unlink()
            git("add", "-u", path)
            self.assertEqual(0, index()[0])
            write(path, "// ordinary source\n")
            git("add", path)
            git("mv", path, "src/ObsoleteReadLease.cs")
            self.assertIn(f"[{lint.ARCHETYPES}]", index()[1])


if __name__ == "__main__":
    unittest.main()
