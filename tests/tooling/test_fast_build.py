import json
import os
from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tooling"))
from fast_build import application, deployment_candidate, managed
from unittest.mock import patch


class FastBuildTests(unittest.TestCase):
    def setUp(self):
        scope = tempfile.TemporaryDirectory(dir=os.environ["NEXUS_TEST_ROOT"])
        self.addCleanup(scope.cleanup)
        self.root = Path(scope.name)

    def file(self, root, name, body):
        target = root / name
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(body, encoding="utf-8", newline="\n")
        return target

    def test_web_only_change_leaves_host_and_launcher_compilation_reusable(self):
        host = self.root / "source"
        self.file(host, "apps/host/NexusPipeline.Host.csproj", "<Project/>")
        self.file(host, "apps/launcher/NexusPipeline.Launcher.csproj", "<Project/>")
        self.file(host, "build", """import pathlib
import sys
target = pathlib.Path(sys.argv[sys.argv.index("--output") + 1])
target.mkdir(parents=True, exist_ok=True)
(target / (pathlib.Path(sys.argv[1]).stem + ".exe")).write_bytes(b"compiled")
""")
        temp = self.root / "dotnet"
        env = dict(os.environ, NUGET_PACKAGES=str(self.root / "packages"))
        sdk = {"path": sys.executable}
        _, inputs, projects = managed(host, temp, env, sdk, 2, {}, force=False)
        self.assertEqual(["Host", "Launcher"], projects)
        self.file(host, "apps/web/src/entry.ts", "export const changed = 1;")
        _, unchanged, projects = managed(host, temp, env, sdk, 2, inputs, force=False)
        self.assertEqual([], projects)
        self.assertEqual(inputs, unchanged)
        self.file(host, "apps/host/Program.cs", "class Changed {}")
        _, changed, projects = managed(host, temp, env, sdk, 2, inputs, force=False)
        self.assertEqual(["Host"], projects)
        self.file(host, "contracts/schemas/control.schema.json", "{}")
        _, changed, projects = managed(host, temp, env, sdk, 2, changed, force=False)
        self.assertEqual(["Host"], projects)
        self.file(host, "tests/fixtures/HostUpdateTrust.cs", "class TestTrust {}")
        _, _, projects = managed(host, temp, env, sdk, 2, changed, force=False)
        self.assertEqual(["Host"], projects)

    def test_fast_candidate_carries_the_entire_unpacked_payload(self):
        slot = self.root / "slot"
        host, launcher, web, plugins = (slot / name for name in ("host", "launcher", "web", "plugins"))
        self.file(host, "NexusPipeline.Host.exe", "host")
        self.file(host, "NexusPipeline.Host.dll", "dependency")
        self.file(launcher, "NexusPipeline.Launcher.exe", "launcher")
        self.file(host, "runtimes/win-x64/native/fixture.dll", "native")
        self.file(web, "index.html", "<html>")
        self.file(plugins, "index.json", "{}")
        self.file(plugins, "sample/manifest.json", "{}")
        app, rows, stamps = application(slot, {}, {"Host": host, "Launcher": launcher}, web, plugins, {})
        with patch("fast_build.hash_file", side_effect=AssertionError("Warm assembly read unchanged content")):
            self.assertEqual((app, rows, stamps), application(
                slot, {}, {"Host": host, "Launcher": launcher}, web, plugins, stamps))
        assembly = json.loads((app / "assembly.json").read_bytes())
        self.assertEqual(("nexus.fast.assembly", 1, "fast", "PASS_FAST_ASSEMBLED"),
                         tuple(assembly[key] for key in ("format", "version", "profile", "status")))
        self.assertEqual({"NOT_RUN"}, set(assembly["checks"].values()))
        stage, candidate = deployment_candidate(slot, app, rows)
        expected = {"NexusPipeline.exe", "NexusPipeline.Host.dll", "assembly.json", "runtimes/win-x64/native/fixture.dll",
                    "resources/desktop/NexusPipeline.Launcher.exe", "resources/web/index.html",
                    "resources/fast-plugins/index.json", "resources/fast-plugins/sample/manifest.json"}
        self.assertEqual({"release-payload/" + name for name in expected}, {row["path"] for row in candidate})
        self.assertEqual((app / "assembly.json").read_bytes(), (stage / "release-payload/assembly.json").read_bytes())
        for name in ("index.json", "sample/manifest.json"):
            stable = app / "resources/fast-plugins" / name
            staged = stage / "release-payload/resources/fast-plugins" / name
            self.assertEqual(1, stable.stat().st_nlink)
            self.assertEqual(1, staged.stat().st_nlink)
            self.assertFalse(stable.samefile(staged))
