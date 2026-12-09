from contextlib import ExitStack
import json
import os
from pathlib import Path
import sys
import tempfile
from time import monotonic
import unittest
from unittest.mock import patch
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tooling"))
from artifact_lock import artifact_lock
from ci_check import local_scope
from desktop_bundle import bundle_desktop
from orchestrate_build import BuildRun, invoke
from product_assembly import next_sequence
from product_publish import PROJECTS, publish_components, publish_product, verify_compilation
from source_snapshot import digest, write_json


class BuildOrchestrationTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory(dir=os.environ["NEXUS_TEST_ROOT"])
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name).resolve()
        self.slot = self.root / "slot"
        self.slot.mkdir()

    def test_failed_dependency_is_blocked_and_next_run_retries(self):
        def fail(log):
            raise ValueError("package failed")

        def success(log):
            log.write_text("ok", encoding="utf-8")

        reports = self.root / "reports"
        first = BuildRun(self.slot, reports, "dev", 2, monotonic())
        first.step("compile", success)
        first.step("package", fail, ("compile",))
        first.step("assemble", success, ("package",))
        self.assertEqual("FAIL", first.publish()["status"])
        self.assertEqual("BLOCKED", first.nodes["assemble"]["status"])
        self.assertFalse(Path(first.nodes["assemble"]["log"]).exists())

        retry = BuildRun(self.slot, reports, "dev", 2, monotonic())
        retry.step("compile", success)
        retry.step("package", success, ("compile",))
        retry.step("assemble", success, ("package",))
        self.assertEqual("PASS", retry.publish()["status"])
        self.assertTrue(Path(first.nodes["package"]["log"]).is_file())

    def test_new_store_generation_preserves_monotonic_sequence(self):
        previous = next_sequence(self.root)
        self.assertGreater(next_sequence(self.root), previous)

    def test_deleted_plugin_does_not_expand_local_build_scope(self):
        host = self.root / "host"
        partner = self.root / "plugins-repo"
        remaining = partner / "plugins/managed/remaining"
        remaining.mkdir(parents=True)
        write_json(remaining / "extension.json", {"extensionId": "remaining"})
        deleted = "plugins/specialized/removed"
        partner_changes = [deleted + "/extension.json", deleted + "/adapter/main.js"]
        prior = (deleted + "/extension.json\0plugins/managed/remaining/extension.json\0").encode()
        with (patch("ci_check.difference", side_effect=[([], None), (partner_changes, None)]),
              patch("ci_check.git", return_value=prior)):
            scope = local_scope(host, partner, "dev")
        self.assertEqual([], scope["extensions"])
        self.assertEqual(partner_changes, scope["changedPaths"]["plugins"])

    def test_invocation_scrubs_signing_environment(self):
        with (patch.dict(os.environ, NEXUS_SIGNING_KEY="secret", NEXUS_SIGNING_PASSPHRASE="secret"),
              patch("orchestrate_build.subprocess.run") as command):
            invoke(self.slot / "version.log", self.root, [sys.executable, "--version"], signing_key=None)
        self.assertFalse(any(key.startswith("NEXUS_SIGNING_") for key in command.call_args.kwargs["env"]))

    def test_desktop_outer_cache_verifies_existing_runtime(self):
        source = self.root / "repo"
        desktop = source / "apps/desktop"
        desktop.mkdir(parents=True)
        (source / "tooling").mkdir()
        (source / "tooling/desktop_bundle.py").write_bytes(b"producer")
        (desktop / "nexuspipeline.ico").write_bytes(b"icon")
        write_json(desktop / "runtime-profile.json", dict(schemaVersion=1, id="win-x64-en-zh-v1",
            locales=["en-US", "zh-CN"], fallbackLocale="en-US", dependencyFiles=[]))
        archive, asar = self.root / "electron.zip", self.root / "app.asar"
        with zipfile.ZipFile(archive, "w") as runtime_zip:
            runtime_zip.writestr("electron.exe", b"unbranded")
        asar.write_bytes(b"asar")
        write_json(desktop / "runtime-lock.json", dict(version="fixture", sizeBytes=archive.stat().st_size,
                                                       sha256=digest(archive.read_bytes())))
        runtime = {name: (b"unbranded", "electron-runtime")
                   for name in ("NexusPipeline.Desktop.exe", "locales/en-US.pak", "locales/zh-CN.pak")}
        output = self.slot / "desktop"
        with (patch("desktop_bundle.pack_application", return_value=(asar, {})),
              patch("desktop_bundle.runtime_files", side_effect=lambda *_: dict(runtime)) as unpack,
              patch("desktop_bundle.brand_executable", return_value=(b"branded", dict(iconSha256=digest(b"icon"),
                    sourceExecutableSha256=digest(b"unbranded"),
                    producerSha256=digest(b"producer"), executableSha256=digest(b"branded")))) as brand):
            self.assertFalse(bundle_desktop(source, archive, output)["reusedRuntime"])
            self.assertTrue(bundle_desktop(source, archive, output)["reusedRuntime"])
            self.assertEqual((1, 1), (unpack.call_count, brand.call_count))
            receipt = output / "desktop-bundle.json"
            saved = json.loads(receipt.read_bytes())
            saved["runtime"]["version"] = "other"
            write_json(receipt, saved)
            self.assertFalse(bundle_desktop(source, archive, output)["reusedRuntime"])
            self.assertEqual("fixture", json.loads(receipt.read_bytes())["runtime"]["version"])
            saved = json.loads(receipt.read_bytes())
            saved["branding"]["sourceExecutableSha256"] = digest(b"other")
            write_json(receipt, saved)
            self.assertFalse(bundle_desktop(source, archive, output)["reusedRuntime"])
            (output / "NexusPipeline.Desktop.exe").write_bytes(b"changed")
            with self.assertRaisesRegex(ValueError, "Changed bytes"):
                bundle_desktop(source, archive, output)

    def test_publish_dependencies_and_failure_isolation(self):
        def perform(*args):
            project, binding, sha, jobs = args[-4:]
            self.assertEqual(2, jobs)
            if project == "Host":
                raise ValueError("host failed")
            if project == "Uninstaller":
                self.assertEqual("Installer", sha)
            return [dict(sha256=project)], dict(project=project)

        report = dict(executionLevel="asInvoker")
        with patch("product_publish.publish_component", side_effect=perform):
            with self.assertRaisesRegex(ValueError, "host failed"):
                publish_components(None, None, None, None, None, self.root, None, report, None, 2)
        self.assertEqual(list(PROJECTS), [item["project"] for item in report["commands"]])
        self.assertEqual("BLOCKED", report["commands"][2]["status"])

    def test_standalone_product_publish_honors_an_existing_producer_lock(self):
        source = self.root / "source"
        source.mkdir()
        output = self.slot / "publication"
        with artifact_lock(output), self.assertRaisesRegex(ValueError, "Another producer"):
            publish_product(source, self.slot / "host", output, self.root / "electron.zip", "test", acceptance=True, build_receipt=None, jobs=2)
        self.assertFalse(output.exists())

    def test_compile_receipt_preserves_git_source(self):
        build_root = self.slot
        frozen = build_root / "source"
        frozen.mkdir()
        manifest = b'{"files": []}'
        sha = digest(manifest)
        manifest_path = build_root / "source-manifests" / (sha + ".json")
        manifest_path.parent.mkdir()
        manifest_path.write_bytes(manifest)
        git = dict(sourceMode="git-commit", sourceCommit="a" * 40, sourceTree="b" * 40)
        source = dict(git, sourceSnapshotHash=sha, sourceManifestPath=str(manifest_path), exportRoot=str(frozen), fileCount=0)
        names = ["NexusPipeline." + name for name in PROJECTS]
        web = dict(status="PASS", source=source, output=str(build_root / "web-workspace/apps/web/dist"),
                   componentInputs=dict(sha256="web"), artifacts=[], originalReceiptSha256="original")
        component = dict(projectNames=names, context=dict(dotnet={}))
        build = dict(status="PASS", profile="production", exitCode=0, compileExitCode=0, runId="fixture",
                     responsibilities=dict(lint=dict(status="PASS")),
                     source=source, web=web, componentInputs=dict(component, webInputs="web", webArtifacts=[]),
                     requestedProjects=names, projectInputs={name: {} for name in names}, restoreLocks=None)
        receipt = build_root / "runs/fixture/build-receipt.json"
        write_json(receipt, build)
        methods = dict(source_files=[], git_identity=git, resolve_sdk={}, artifact_records=[],
                       read_build_binaries=[], capture_build=[])
        with ExitStack() as stack:
            for name, value in methods.items():
                stack.enter_context(patch("product_publish." + name, return_value=value))
            verified, _, _ = verify_compilation(self.root, build_root, receipt, "production", {})
            self.assertEqual(git, {name: verified["source"][name] for name in git})
            build["web"] = {**web, "artifacts": [{"path": "tampered"}]}
            write_json(receipt, build)
            with self.assertRaisesRegex(ValueError, "Web artifacts changed"):
                verify_compilation(self.root, build_root, receipt, "production", {})
