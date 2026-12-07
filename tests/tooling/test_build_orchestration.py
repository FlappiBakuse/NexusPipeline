from contextlib import ExitStack
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
from threading import Barrier
from types import SimpleNamespace
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tooling"))
from artifact_lock import artifact_lock
from desktop_bundle import bundle_desktop
from orchestrate_build import BuildRun, build_local, file_record, invoke, next_sequence, toolchain
from product_publish import PROJECTS, publish_components, publish_product, reusable_restore, verify_compilation
from sdk_packages import compile_inputs, reusable_sdk
from source_snapshot import digest, write_json


class BuildOrchestrationTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory(dir=os.environ["NEXUS_TEST_ROOT"])
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name).resolve()
        self.slot = self.root / "slot"
        self.slot.mkdir()

    def test_failed_dependency_resume_and_cache_corruption(self):
        def success(log):
            log.write_text("ok")
            path = self.slot / "binary"
            path.write_bytes(b"binary")
            return {"receipt": str(path)}, [path]

        def failure(log):
            raise ValueError("node failure")

        first = BuildRun(self.slot, self.root / "reports", "dev", 2, {}, started=None)
        first.step("compile", {}, [], success, cache=True)
        first.step("package", {}, ["compile"], failure, cache=True)
        first.step("assemble", {}, ["package"], success, cache=True)
        self.assertEqual(["BUILT", "FAILED", "BLOCKED"], [row["status"] for row in first.records.values()])
        second = BuildRun(self.slot, self.root / "reports", "dev", 2, {}, started=None)
        second.step("compile", {}, [], failure, cache=True)
        second.step("package", {}, ["compile"], success, cache=True)
        self.assertEqual(["REUSED", "BUILT"], [row["status"] for row in second.records.values()])
        (self.slot / "binary").write_bytes(b"corrupted")
        third = BuildRun(self.slot, self.root / "reports", "dev", 2, {}, started=None)
        third.step("compile", {}, [], success, cache=True)
        self.assertEqual("FAILED", third.records["compile"]["status"])

    def test_new_store_generation_preserves_monotonic_sequence(self):
        previous = next_sequence(self.root)
        self.assertGreater(next_sequence(self.root), previous)

    def test_acceptance_detects_artifact_timestamp_changes_without_hashing_cache(self):
        tree = dict(root=str(self.slot / "payload"), paths=["artifact.dll"])
        path = Path(tree["root"]) / "artifact.dll"
        path.parent.mkdir()
        path.write_bytes(b"original")
        initial_stamp = path.stat()
        run = BuildRun(self.slot, self.root / "reports", "acceptance", 2, {}, started=None)
        run.step("compile", {}, [], lambda log: (dict(trees=[tree]), [path]), cache=True)
        path.write_bytes(b"modified")
        os.utime(path, ns=(initial_stamp.st_atime_ns, initial_stamp.st_mtime_ns + 1_000_000_000))
        self.assertEqual(initial_stamp.st_size, path.stat().st_size)
        replay = BuildRun(self.slot, self.root / "reports", "acceptance", 2, {}, started=None)
        replay.step("compile", {}, [], lambda log: self.fail("Cached corruption must remain a failure"), cache=True)
        self.assertEqual("FAILED", replay.records["compile"]["status"])
        self.assertEqual("Cached node evidence changed", replay.records["compile"]["error"])

    def test_invocation_scrubs_signing_environment(self):
        with (patch.dict(os.environ, NEXUS_SIGNING_KEY="secret", NEXUS_SIGNING_PASSPHRASE="secret"),
              patch("orchestrate_build.subprocess.run") as command):
            invoke(self.slot / "version.log", self.root, [sys.executable, "--version"], signing_key=None)
        self.assertFalse(any(key.startswith("NEXUS_SIGNING_") for key in command.call_args.kwargs["env"]))

    def test_sdk_resolution_change_invalidates_outer_node_with_same_launcher(self):
        npm = self.root / "node_modules/npm/bin/npm-cli.js"
        npm.parent.mkdir(parents=True)
        npm.write_bytes(b"npm")
        node = self.root / "node.exe"
        node.write_bytes(b"node")
        actual = dict(path=str(self.root / "dotnet.exe"), version="10.0.100", directory="first")
        with (patch("orchestrate_build.shutil.which", return_value=str(node)),
              patch("orchestrate_build.resolve_sdk", side_effect=[actual, dict(actual, version="10.0.200", directory="second")]),
              patch("orchestrate_build.subprocess.check_output", return_value="11.0.0")):
            for signature in (toolchain(self.root), toolchain(self.root)):
                run = BuildRun(self.slot, self.root / "reports", "dev", 2, {}, started=None)
                run.step("host-compile", signature, [], lambda log: ({}, []), cache=True)
                self.assertEqual("BUILT", run.records["host-compile"]["status"])

    def test_generated_sdk_contract_bytes_invalidate_compile_reuse(self):
        path = "NexusPipeline.Extensibility/release/NexusPipeline.Extensibility.dll"
        binary = self.slot / "build/bin" / path
        binary.parent.mkdir(parents=True)
        binary.write_bytes(b"sdk")
        node = self.root / "node.exe"
        node.write_bytes(b"node")
        npm = self.root / "node_modules/npm/bin/npm-cli.js"
        npm.parent.mkdir(parents=True)
        npm.write_bytes(b"npm")
        producer = dict(profile="test", componentInputs=dict(context={}))
        with patch("sdk_packages.read_build_binaries", return_value=[
                dict(path=path, sizeBytes=3, sha256=digest(b"sdk"))]):
            first = compile_inputs(self.slot, producer, [], {}, {}, str(node), {"ui-types.json": b"old"})
            second = compile_inputs(self.slot, producer, [], {}, {}, str(node), {"ui-types.json": b"new"})
        self.assertNotEqual(first, second)

    def test_acceptance_rebuilds_changed_plugin_in_another_candidate_and_runs_branches_in_parallel(self):
        ready = Barrier(2)
        args = SimpleNamespace(mode="acceptance", jobs=2, maa_archive=None, electron_archive=self.root / "electron.zip")
        args.electron_archive.write_bytes(b"electron")
        scope = dict(projects=["NexusPipeline.Host"], extensions=["alpha"], web=True, desktop=True)
        package_set = self.root / "packages.json"
        write_json(package_set, dict(runs=[{"label": str(i)} for i in range(14)]))
        package = dict(packageSet=str(package_set), frontends=list(range(5)))

        def compile_sdk(*_):
            ready.wait(timeout=10)
            return dict(receipt="sdk"), []

        def publish(*_):
            ready.wait(timeout=10)
            return {}, []

        signed = Barrier(2)
        sequences = {}

        def sign(log, host, root, packages, channel, sequence, producer_sha256, frozen):
            self.assertEqual(digest(b"[]"), producer_sha256)
            self.assertIs(frozen, frozen_packages)
            sequences[channel] = sequence
            signed.wait(timeout=10)
            root.mkdir(parents=True)
            bundle = root / "bundle"
            bundle.mkdir()
            catalog = bundle / "catalog.json"
            write_json(catalog, dict(entries=[dict(extensionId=str(i), packageVersion="1.0.0",
                artifact=dict(sha256=str(sequence)), manifestSha256="fixture") for i in range(14)]))
            receipt = root / "store.json"
            write_json(receipt, dict(files=[dict(file_record(catalog), path=catalog.name)]))
            return dict(receipt=str(receipt), bundle=str(bundle)), [receipt, catalog]

        def assemble_application(log, cwd, command, **_):
            app = Path(command[command.index("--output") + 1])
            store = Path(command[command.index("--bundle-root") + 1])
            from product_assembly import copy_initial
            name = "package-info/initial-extensions/store.json"
            copy_initial(app, {name: store.joinpath("store.json").read_bytes()})
            write_json(app / "assembly.json", dict(status="PASS_APPLICATION_ASSEMBLED", acceptance=True,
                       files=[], initialExtensions=dict(files=[dict(path=name)])))

        runs = []
        manifest = self.root / "manifest.json"
        write_json(manifest, dict(files=[]))
        host_result = dict(source=dict(sourceManifestPath=str(manifest)))
        frozen_packages = [({}, {}, self.root / "package.zip")]
        with (patch("orchestrate_build.scopes", return_value=scope),
              patch("orchestrate_build.host_compile", return_value=(host_result, [])),
              patch("orchestrate_build.sdk_compile", side_effect=compile_sdk) as sdk,
              patch("orchestrate_build.publish_host", side_effect=publish) as product,
              patch("orchestrate_build.build_packages") as build_packages,
              patch("release_catalog.package_inputs", return_value=frozen_packages) as freeze,
              patch("orchestrate_build.sign_store", side_effect=sign),
              patch("orchestrate_build.invoke", side_effect=assemble_application)):
            for revision in ("first", "second"):
                # Identical Host and SDK artifacts, different plugin outputs.
                package_file = self.root / (revision + ".zip")
                package_file.write_bytes(revision.encode())
                build_packages.return_value = (dict(package, revision=revision), [package_file])
                run = BuildRun(self.slot, self.root / "reports", "acceptance", 2, {}, started=None)
                if runs:
                    sdk.side_effect = None
                    sdk.return_value = (dict(receipt="sdk"), [])
                    product.side_effect = AssertionError("Host publication should be reused")
                build_local(args, run, self.root, self.root, self.root, [],
                            dict(host={}, plugins=revision, toolchain={}, electron={}, maa={}, producerSourceSha256="source-digest"))
                self.assertEqual("PASS", run.publish(final=True)["status"])
                runs.append(Path(run.records["application"]["result"]["candidateRoot"]))
                self.assertLess(sequences["develop"], sequences["stable"])
        self.assertEqual(2, freeze.call_count)
        self.assertNotEqual(*runs)
        self.assertTrue(all((candidate / "release-payload/assembly.json").is_file() for candidate in runs))
        self.assertEqual(str(runs[1]), json.loads((self.slot / "application-current.json").read_bytes())["candidateRoot"])

    def test_sdk_reuse_verifies_package_and_consumer_bytes(self):
        receipt = self.slot / "runs/first/sdk-consumer-receipt.json"
        receipt.parent.mkdir(parents=True)
        archive, consumer = (receipt.parent / name for name in ("sdk.nupkg", "consumer.dll"))
        archive.write_bytes(b"sdk")
        consumer.write_bytes(b"consumer")
        saved = dict(status="PASS", compileInputs="key", validationMode="compile-only",
                     packages=[file_record(archive)], consumerArtifacts=[file_record(consumer)], commands=[])
        write_json(receipt, saved)
        write_json(self.slot / "sdk-consumers-current.json", dict(receipt=str(receipt), **saved))
        self.assertEqual((receipt, saved), reusable_sdk(self.slot, "key"))
        self.assertIsNone(reusable_sdk(self.slot, "different"))
        consumer.write_bytes(b"damaged")
        with self.assertRaisesRegex(ValueError, "consumer evidence changed"):
            reusable_sdk(self.slot, "key")

    def test_desktop_outer_cache_verifies_existing_runtime(self):
        source = self.root / "repo"
        desktop = source / "apps/desktop"
        desktop.mkdir(parents=True)
        (source / "tooling").mkdir()
        for name in ("desktop_branding.py", "desktop_bundle.py"):
            (source / "tooling" / name).write_bytes(b"producer")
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
                publish_components(None, None, None, None, None, None, None, self.root, None, report, None, 2)
        self.assertEqual(list(PROJECTS), [item["project"] for item in report["commands"]])
        self.assertEqual("BLOCKED", report["commands"][2]["status"])

    def test_standalone_product_publish_honors_an_existing_producer_lock(self):
        source = self.root / "source"
        source.mkdir()
        output = self.slot / "publication"
        with artifact_lock(output), self.assertRaisesRegex(ValueError, "Another producer"):
            publish_product(source, self.slot / "host", output, self.root / "electron.zip", "test", acceptance=True, build_receipt=None, jobs=2)
        self.assertFalse(output.exists())

    def test_restore_requires_exact_assets(self):
        assets = self.slot / "sdk/project.assets.json"
        assets.parent.mkdir()
        assets.write_bytes(b"assets")
        receipt = self.root / "restore.json"
        write_json(receipt, dict(format="nexus.product.restore", version=1, inputs="rid+locks", files=[
            dict(path="sdk/project.assets.json", sha256=digest(b"assets"))]))
        self.assertTrue(reusable_restore(receipt, self.slot, "rid+locks"))
        self.assertFalse(reusable_restore(receipt, self.slot, "different rid"))
        assets.write_bytes(b"bad")
        self.assertFalse(reusable_restore(receipt, self.slot, "rid+locks"))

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
        component = dict(projectNames=names)
        build = dict(status="PASS", profile="production", exitCode=0, compileExitCode=0, runId="fixture",
                     sdkApi=dict(exitCode=0), sourceBoundaries=dict(exitCode=0), responsibilities=dict(lint=dict(status="PASS")),
                     source=source, web=web, componentInputs=dict(component, webInputs="web", webArtifacts=[]),
                     requestedProjects=names, projectInputs={name: {} for name in names}, restoreLocks=None)
        receipt = build_root / "runs/fixture/build-receipt.json"
        write_json(receipt, build)
        methods = dict(source_files=[], git_identity=git, verified_source_files={}, resolve_sdk={},
                       solution_inputs=component, project_inputs=build["projectInputs"], reuse_web=web,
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
