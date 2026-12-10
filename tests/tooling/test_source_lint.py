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

    def test_meta_lint_guide_completeness(self):
        self.assertEqual(24, len(lint.GUIDES), "META_LINT_GUIDE_COMPLETENESS")
        for rule, guide in lint.GUIDES.items():
            with self.subTest(rule=rule):
                self.assertEqual(4, len(guide), "META_LINT_GUIDE_COMPLETENESS")
                self.assertTrue(all(isinstance(value, str) and value.strip() for value in guide))
                output = lint.diagnostic("example", 7, rule, "hit")
                self.assertTrue(output.startswith(f"example:7: [{rule}] 原因: {guide[0]} (hit)\n"))
                for label, value in zip(("禁止绕过", "替代方案", "复验命令"), guide[1:], strict=True):
                    self.assertIn(f"  {label}: {value}", output)

    def test_explicit_gc_and_production_only(self):
        for source in ("GC.Collect();\n", "System.GC /* comment */ .\nWaitForPendingFinalizers ();\n"):
            with self.subTest(source=source):
                self.assertIn(f"[{lint.GC}]", self.scan(source))
                self.assertEqual("", self.scan(source, "tests/Example.cs"))
        self.assertEqual("", self.scan('// GC.Collect();\nvar help = @"GC.WaitForPendingFinalizers();";\n'))
        self.assertEqual("", self.scan('var help = $"Example: {Format("GC.Collect();")}";\n'))

    def test_unfinished_stub_uses_executable_tokens(self):
        source = "int Read() => throw /* detail */ new global::System.NotImplementedException();\n"
        self.assertIn(f"[{lint.STUB}]", self.scan(source))
        self.assertEqual("", self.scan(source, "tests/Example.cs"))
        self.assertEqual("", self.scan('/* TODO: throw new NotImplementedException(); */\n'
                                       'var text = """throw new NotImplementedException();""";\n'
                                       'var type = typeof(NotImplementedException);\n'))

    def test_browser_secret_storage_matches_exact_keys(self):
        path = "apps/web/src/storage.ts"
        for source in (
            "localStorage.setItem('TOKEN', value);\n",
            "window.sessionStorage.getItem(\"password\");\n",
            "globalThis.localStorage['refreshToken'];\n",
            "document.cookie = 'Credential=' + value;\n",
            "document.cookie.includes('secret=');\n",
        ):
            with self.subTest(source=source):
                self.assertIn(f"[{lint.BROWSER_SECRET}]", self.scan(source, path))
        self.assertEqual("", self.scan(
            "localStorage.setItem('theme', 'dark');\n"
            "localStorage.setItem('tokenDisplayMode', 'short');\n"
            "localStorage.getItem('token' + 'DisplayMode');\n"
            "sessionStorage.getItem(~key);\n"
            "document.cookie = 'cookieConsent=yes';\n"
            "service.localStorage.getItem('password');\n"
            "// sessionStorage.getItem('token');\n"
            "const help = \"localStorage.getItem('token')\";\n", path))

    def test_plugins_sdk_only_is_opt_in_and_resolves_paths(self):
        policy = {**self.policy, "enforcePluginsSdkOnly": True}
        frontend = "plugins/managed/sample/frontend/src/index.ts"
        project = "plugins/managed/sample/worker/Sample.csproj"

        def reference(include):
            return f'<Project><ItemGroup><ProjectReference Include="{include}" /></ItemGroup></Project>\n'

        for path, source in (
            (self.path, "global using Owner = global::NexusPipeline /* comment */ . Core.Models;\n"),
            (self.path, "using static NexusPipeline.Platform.Owner;\n"),
            (self.path, "using NexusPipeline.Host.Control;\n"),
            (project, reference(r"..\..\..\..\..\NexusPipeline\src\platform\Platform.csproj")),
            (project, reference("$(MSBuildProjectDirectory)/../../../../apps/host/Host.csproj")),
            (frontend, "import x from '../../../../../apps/web/src/host.js';\n"),
            (frontend, "export { x } from '../../../../../../NexusPipeline/apps/web/src/host.js';\n"),
            (frontend, "const host = import('../../../../../../NexusPipeline/apps/web/src/host.js');\n"),
        ):
            with self.subTest(path=path, source=source):
                self.assertIn(f"[{lint.SDK_ONLY}]", self.scan(source, path, policy=policy))
                self.assertEqual("", self.scan(source, path))
        for path, source in (
            (self.path, "using NexusPipeline.Extensibility.Secrets;\n// using NexusPipeline.Host.Control;\n"),
            (project, reference("../Sample.csproj")),
            (project, reference("../../../../adapter-runtime/Adapter.csproj")),
            (project, reference("../../../../../NexusPipeline/sdk/dotnet/NexusPipeline.Extensibility.csproj")),
            (frontend, "import { Panel } from '../../../frontend-ui/src/elements.js';\n"),
            (frontend, "import '../../../../../adapter-runtime/frontend.js';\n"),
            (frontend, "import { connect } from '@nexuspipeline/extension-sdk';\n"),
            (frontend, "const x = from ?? ~value;\n"),
            (frontend, "// import fake from '../../../../../apps/web/src/host.js';\n"),
        ):
            with self.subTest(path=path, source=source):
                self.assertEqual("", self.scan(source, path, policy=policy))

    def test_sync_over_async_targets_tasks_and_preserves_gate_result(self):
        for source in (
            "pending /* comment */ . GetAwaiter().GetResult();\n",
            "Task.WaitAll(first, second);\n",
            "Task.WaitAny(first, second);\n",
            "Task<int> operation = FetchAsync();\noperation.Wait();\n",
            "var operation = Task.Run(Work);\noperation.Wait();\n",
            "Task.Run(() => Work()).Wait();\n",
        ):
            with self.subTest(source=source):
                self.assertIn(f"[{lint.SYNC}]", self.scan(source))
        self.assertEqual("", self.scan("var result = gate.Result;\nmanualEvent.Wait();\n"
                                       "// Task.WaitAll(tasks);\nawait operation;\n"))
        self.assertEqual("", self.scan("operation.GetAwaiter().GetResult();\n",
                                       "src/platform/Emulation/EmulatorTargetService.cs"))

    def test_zero_memory_allows_secret_owners_and_exact_policy_paths(self):
        source = "CryptographicOperations.ZeroMemory(bytes);\n"
        self.assertIn(f"[{lint.ZERO}]", self.scan(source))
        for path in ("src/platform/Security/Owner.cs", "src/core/Secrets/Owner.cs",
                     "apps/host/Control/Cli/ControlCli.cs"):
            with self.subTest(path=path):
                self.assertEqual("", self.scan(source, path))
        self.assertIn(f"[{lint.ZERO}]", self.scan(source, "apps/host/Control/Cli/Another.cs"))
        self.assertEqual("", self.scan(f'// {source}var help = "CryptographicOperations.ZeroMemory(bytes);";\n'))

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
            second = "src/Other.cs"
            write(second, "\n" + allow)
            git("add", lint.POLICY, second)
            status, output = index()
            self.assertEqual(1, status)
            self.assertIn(f"{lint.SLEEP}: 2 > 0", output)
            self.assertIn("total: 2 > 0", output)
            self.assertIn(f"已占用:\n    {path}:1\n    {second}:2", output)
            for name in (path, second):
                (root / name).unlink()
            git("add", "-u", path, second)
            self.assertEqual(0, index()[0])
            write(path, "// ordinary source\n")
            git("add", path)
            git("mv", path, "src/ObsoleteReadLease.cs")
            self.assertIn(f"[{lint.ARCHETYPES}]", index()[1])

    def test_index_runs_staged_script_from_stdin_without_worktree_files(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            env = {key: value for key, value in os.environ.items() if key != "GIT_INDEX_FILE"}
            env["PYTHONIOENCODING"] = "utf-8"
            script = "tooling/source_lint.py"
            (root / "tooling").mkdir()
            (root / script).write_bytes((ROOT / script).read_bytes())
            (root / lint.POLICY).write_bytes((ROOT / lint.POLICY).read_bytes())
            (root / "Example.cs").write_bytes(b"NotATask.Wait();\n")
            subprocess.run(["git", "init", "--quiet"], cwd=root, env=env, check=True)
            subprocess.run(["git", "add", "."], cwd=root, env=env, check=True)
            staged = subprocess.check_output(["git", "show", f":{script}"], cwd=root, env=env)
            for path in (script, lint.POLICY, "Example.cs"):
                (root / path).unlink()
            result = subprocess.run([sys.executable, "-B", "-", "--index"], cwd=root, env=env,
                                    input=staged, capture_output=True)
            self.assertEqual(0, result.returncode, result.stderr.decode() + result.stdout.decode())
            self.assertIn(b"3 files, 0 errors", result.stdout)


if __name__ == "__main__":
    unittest.main()
