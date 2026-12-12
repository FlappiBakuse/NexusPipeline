"""Run Host source checks, builds, packaging and native tests."""
import argparse
import json
from pathlib import Path
import sys

sys.dont_write_bytecode = True

from build_product import build_product
from desktop_bundle import bundle_desktop
from contract_codegen import check_contracts, check_source
from source_lint import check_text, source_names
from version_guard import emit as emit_versions, inspect as inspect_versions
from source_snapshot import export_source
from build_product import update_locks
from sdk_packages import build_sdk
from product_publish import publish_product
from product_assembly import assemble_product
from collections import Counter
from datetime import datetime, timezone
import io
import os
import subprocess
import unittest
import uuid
import xml.etree.ElementTree as ET
from build_product import build_environment, build_product, update_export
from source_snapshot import digest, write_json, external_directory, ordinary_path, read_build_binaries, tree_files
from desktop_bundle import require_no_links, read_desktop_bundle
from product_publish import prepare_bundles, verify_bundles
from build_product import VSTEST
import re
from source_snapshot import digest, ordinary_path, write_json
from source_snapshot import hash_file
import hashlib
import struct
import time
import zlib
from source_snapshot import external_directory, write_json


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    snapshot = commands.add_parser("snapshot", help="Export original source bytes and identity")
    snapshot.add_argument("--output", type=Path, required=True)
    snapshot.add_argument("--git-commit", help="Export only the exact clean commit; this grants no publication qualification")
    check = commands.add_parser("check", help="Check implemented static constraints")
    check.add_argument("--scope", choices=["source", "contracts", "versions", "lint"], required=True)
    check.add_argument("--build-root", type=Path, help="Optional build slot for the lint scope")
    build = commands.add_parser("build", help="Compile a frozen export with external outputs")
    build.add_argument("--profile", choices=["production", "test"], required=True)
    build.add_argument("--output", type=Path, required=True)
    build.add_argument("--project", action="append", help="Compile only explicitly selected project closures")
    build.add_argument("--jobs", type=int)
    build.add_argument("--git-commit", help="Compile the exact clean Git commit")
    test = commands.add_parser("test", help="Run implemented real suites with verified native reports")
    test.add_argument("--group", choices=sorted(PROJECTS.keys() | PYTHON_GROUPS), required=True)
    test.add_argument("--build-root", type=Path, required=True)
    test.add_argument("--output", type=Path, required=True)
    test.add_argument("--method", action="append", help="Select exact native methods within the suite; repeat to batch them. Python accepts one exact ID.")
    test.add_argument("--desktop-bundle", type=Path, help="Owned complete Electron bundle; required only by the exact desktop-maintenance method")
    test.add_argument("--fixture-volume-root", type=Path, help="Explicit existing second-volume root; required only by storage-config-cross-volume")
    dependencies = commands.add_parser("dependencies", help="Update locks from current explicit project pins")
    dependencies.add_argument("--update-locks", action="store_true", required=True)
    dependencies.add_argument("--build-root", type=Path, required=True)
    dependencies.add_argument("--project", action="append", help="Resolve only explicitly selected project closures")
    experiment = commands.add_parser("storage-experiment", help="Run the actual bounded history and image dataset fixture")
    experiment.add_argument("--build-root", type=Path, required=True)
    experiment.add_argument("--output", type=Path, required=True)
    desktop = commands.add_parser("desktop-bundle", help="Assemble the pinned Electron runtime and selected desktop shell")
    desktop.add_argument("--runtime-archive", type=Path, required=True)
    desktop.add_argument("--output", type=Path, required=True)
    sdk = commands.add_parser("sdk-packages", help="Package the current SDK, compile consumers and optionally test lifecycle")
    sdk.add_argument("--build-root", type=Path, required=True)
    sdk.add_argument("--consumer-root", type=Path, required=True)
    sdk.add_argument("--output", type=Path, required=True)
    sdk.add_argument("--cache", type=Path, required=True)
    sdk.add_argument("--compile-only", action="store_true", help="Package and compile consumers without lifecycle tests")
    product = commands.add_parser("product-publish", help="Publish framework-dependent single-file Windows product inputs")
    product.add_argument("--build-root", type=Path, required=True)
    product.add_argument("--output", type=Path, required=True)
    product.add_argument("--runtime-archive", type=Path, required=True)
    product.add_argument("--profile", choices=["production", "test"], required=True)
    product.add_argument("--acceptance", action="store_true", help="Require administrator privileges in a complete local test publication")
    product.add_argument("--build-receipt", type=Path, help="Consume a verified original compile receipt")
    product.add_argument("--jobs", type=int, default=2)
    assembly = commands.add_parser("product-assemble", help="Assemble verified publications into the normal application layout")
    assembly.add_argument("--publication-root", type=Path, required=True)
    assembly.add_argument("--output", type=Path, required=True)
    assembly.add_argument("--bundle-root", type=Path)
    assembly.add_argument("--replace-application", action="store_true")
    args = parser.parse_args()
    root = Path(__file__).resolve().parent.parent
    try:
        if args.command == "product-assemble":
            print(json.dumps(assemble_product(args.publication_root, args.output, args.bundle_root, args.replace_application), ensure_ascii=False, indent=2))
            return 0
        if args.command == "product-publish":
            result = publish_product(root, args.build_root, args.output, args.runtime_archive, args.profile,
                                     acceptance=args.acceptance, build_receipt=args.build_receipt, jobs=args.jobs)
            print(json.dumps(result, ensure_ascii=False, indent=2))
            return 0
        if args.command == "sdk-packages":
            print(json.dumps(build_sdk(root, args.build_root, args.consumer_root, args.output, args.cache, args.compile_only), ensure_ascii=False, indent=2))
            return 0
        if args.command == "desktop-bundle":
            print(json.dumps(bundle_desktop(root, args.runtime_archive, args.output), ensure_ascii=False, indent=2))
            return 0
        if args.command == "snapshot":
            print(json.dumps(export_source(root, args.output, args.git_commit, captured=None), ensure_ascii=False, indent=2))
            return 0
        if args.command == "check":
            if args.scope == "versions":
                return emit_versions(inspect_versions(root))
            if args.scope == "lint":
                return check_text(root, source_names(root))
            if args.build_root is not None:
                raise ValueError("--build-root is only used by check --scope lint")
            return check_source(root) if args.scope == "source" else check_contracts(root)
        if args.command == "test":
            return run_tests(root, args.build_root, args.output, args.group, args.fixture_volume_root, args.method, args.desktop_bundle)
        if args.command == "dependencies":
            return update_locks(root, args.build_root, args.project)
        if args.command == "storage-experiment":
            return run_experiment(root, args.build_root.resolve(), args.output)
        source = export_source(root, args.output, args.git_commit, captured=None) if args.git_commit else None
        return build_product(root, args.output, args.profile, args.project, source=source, runtime_identifier=None, jobs=args.jobs)
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        print(f"ERROR: {error}", file=sys.stderr)
        return 1


DESKTOP_MAINTENANCE_METHOD = "NexusPipeline.StorageTests.MaintenanceBinaryTests.RestartsOwnedDesktop"
PLUGIN_ISOLATION_BROWSER_METHOD = "NexusPipeline.StorageTests.OfflineRemovalTests.ShowsAndRemovesTheIncompatiblePluginInEdge"
EXTERNAL_STORAGE_METHODS = (DESKTOP_MAINTENANCE_METHOD, PLUGIN_ISOLATION_BROWSER_METHOD)


def prepare_output(root, build_root, output):
    marker = output / "test-output-owner.json"
    expected = (json.dumps({"format": "nexus.test.output", "version": 1,
        "repositoryRoot": str(Path(root).resolve(strict=True)), "buildRoot": str(build_root)},
        ensure_ascii=False, sort_keys=True, indent=2) + "\n").encode("utf-8")
    require_no_links(marker)
    if output.exists():
        if not output.is_dir():
            raise ValueError("Test output must be a directory")
        if any(output.iterdir()) and (not marker.is_file() or marker.read_bytes() != expected):
            raise ValueError("Test output is not owned by this repository and build root")
    output.mkdir(parents=True, exist_ok=True)
    if not marker.exists():
        with marker.open("xb") as stream:
            stream.write(expected)


def run_tests(root, build_root, output, group, fixture_volume_root, method, desktop_bundle):
    build_root, output = (external_directory(root, path) for path in (build_root, output))
    methods = [method] if isinstance(method, str) else list(method or [])
    if method is not None and (not methods or len(methods) != len(set(methods))):
        raise ValueError("Select distinct, nonempty test identities")
    selection = select_tests(root, group, methods)
    if selection["python"] and len(methods) > 1:
        raise ValueError("Python accepts one exact test ID")
    method = methods[0] if len(methods) == 1 else tuple(methods) if methods else None
    needs_desktop = group == "storage" and DESKTOP_MAINTENANCE_METHOD in methods
    if needs_desktop != (desktop_bundle is not None) or needs_desktop and len(methods) != 1:
        raise ValueError("The exact desktop-maintenance method requires its own desktop bundle invocation")
    if needs_desktop:
        read_desktop_bundle(root, desktop_bundle)
    if (group == "storage-config-cross-volume") != (fixture_volume_root is not None):
        raise ValueError("The cross-volume suite requires an explicit second-volume fixture root")
    if fixture_volume_root is not None and not ordinary_path(fixture_volume_root).is_dir():
        raise ValueError("The second-volume fixture directory must already exist")
    prepare_output(root, build_root, output)
    if not selection["python"]:
        build_root /= "test-win-x64"
    run_id = uuid.uuid4().hex
    run = output / run_id
    run.mkdir()
    projects = selection["projects"]
    receipt = dict(group=group, runId=run_id, methodFilter=method, selection=selection,
                   preparation=dict(status="NOT_RUN", exitCode=None),
                   responsibilities=dict(lint="NOT_RUN", typecheck="NOT_RUN", test="NOT_RUN", build="NOT_RUN"))
    try:
        source = update_export(root, build_root, captured=None)
        frozen = Path(source["exportRoot"])
        receipt["source"] = source
        if projects:
            code = build_product(root, build_root, "test", projects, source=source,
                                 runtime_identifier=None if selection["python"] else "win-x64", jobs=None)
            receipt["preparation"] = dict(status="FAIL" if code else "PASS", exitCode=code)
            if code:
                return write_result(run, dict(receipt, status="FAIL", exitCode=code, reason="test_preparation_failed"))
            build = json.loads((build_root / "build-receipt.json").read_bytes())
            receipt["buildReceipt"] = str(build_root / "runs" / build["runId"] / "build-receipt.json")
            receipt["buildSource"] = build["source"]
            binaries, records = capture_binary_inputs(build_root, run, group, projects,
                                                      verified_records=read_build_binaries(build))
            receipt["applicationBinaryInputs"] = binaries
        if selection["python"]:
            result = run_python(frozen, build_root, run, group, method, live_root=root)
            receipt["preparation"].update(result.pop("preparation", {}))
        else:
            sdk = build["componentInputs"]["context"]["dotnet"]
            bundle_inputs = prepare_bundles(frozen, build_root, run, selection["methods"])
            result = run_dotnet(frozen, build_root, run, group, fixture_volume_root, method, desktop_bundle,
                                assemblies=selection["assemblies"], fixture_projects=selection["fixtureProjects"],
                                bundle_inputs=bundle_inputs, sdk=sdk)
        if projects:
            verify_binary_inputs(build_root, records, projects)
            binaries["verifiedUnchangedAfterRun"] = True
        if receipt["preparation"]["status"] not in ("FAIL", "BLOCKED"):
            receipt["responsibilities"]["test"] = result["status"]
        coverage = "default-group" if result.get("deferredMethods") else "complete-group"
        if methods:
            coverage = "selected-method-only" if len(methods) == 1 else "selected-methods-only"
        return write_result(run, dict(result, **receipt, coverage=coverage))
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        print(f"ERROR: {error}", file=sys.stderr)
        receipt["preparation"] = dict(status="FAIL", exitCode=1)
        return write_result(run, dict(receipt, status="FAIL", exitCode=1, reason="test_inputs_failed", error=str(error)))


def write_result(run_root, result):
    path = run_root / "test-receipt.json"
    write_json(path, result)
    print(json.dumps({"group": result["group"], "status": result["status"], "receipt": str(path)}))
    return result["exitCode"]


def run_dotnet(source_root, build_root, run_root, group, fixture_volume_root, method, desktop_bundle, *, assemblies,
               fixture_projects, bundle_inputs, sdk):
    binaries = [str(build_root / f"build/bin/{assembly}/release/{assembly}.dll") for assembly in assemblies]
    report = run_root / (group + ".trx")
    command = native_test_launcher(sdk, group, method) + binaries + [f"/Logger:trx;LogFileName={group}.trx",
               f"/ResultsDirectory:{run_root}"]
    selection = suite_filter(source_root, group, method)
    if selection is not None:
        command.append("/TestCaseFilter:" + selection)
    env = os.environ.copy()
    env.pop("NEXUS_TEST_BUNDLE_ROOT", None)
    if bundle_inputs is not None:
        env["NEXUS_TEST_BUNDLE_ROOT"] = bundle_inputs['root']
    if "exec" in command[:2]:
        env.update(VSTEST_DOTNET_ROOT_PATH=str(Path(command[0]).parent),
                   VSTEST_DOTNET_ROOT_ARCHITECTURE="X64")
    env.pop("NEXUS_TEST_DESKTOP_BUNDLE", None)
    if desktop_bundle is not None:
        env["NEXUS_TEST_DESKTOP_BUNDLE"] = str(desktop_bundle.resolve(strict=True))
    env.pop("NEXUS_TEST_VOLUME_ROOT", None)
    if fixture_volume_root is not None:
        volume_runtime = fixture_volume_root / run_root.name
        volume_runtime.mkdir()
        env["NEXUS_TEST_VOLUME_ROOT"] = str(volume_runtime)
    env.update(TEMP=str(run_root), TMP=str(run_root), DOTNET_CLI_UI_LANGUAGE="en-US",
               DOTNET_ADD_GLOBAL_TOOLS_TO_PATH="false", DOTNET_CLI_TELEMETRY_OPTOUT="1",
               DOTNET_CLI_HOME=str(build_root.parent / "cache/dotnet-home"))
    if group in STORAGE_GROUPS or group in ("windows", "windows-secrets"):
        runtime = run_root / "runtime"
        runtime.mkdir()
        env.update(NEXUS_TEST_ROOT=str(runtime), NEXUS_TEST_PYTHON_EXE=str(Path(sys.executable).resolve()))
        for variable, project, name in (
            ("NEXUS_MANAGED_EXTENSION_FIXTURE_DLL", "ManagedExtension", "NexusPipeline.ControlledExtension.dll"),
            ("NEXUS_ANDROID_TOOL_FIXTURE_EXE", "AndroidTool", "AndroidTool.exe"),
            ("NEXUS_TARGET_GAME_FIXTURE_EXE", "TargetGame", "TargetGame.exe"),
            ("NEXUS_PROCESS_FIXTURE_EXE", "OwnedWriter", "OwnedWriter.exe"),
            ("NEXUS_TEST_HOST_EXE", "NexusPipeline.Host", "NexusPipeline.Host.exe"),
            ("NEXUS_TEST_INSTALLER_EXE", "NexusPipeline.Installer", "NexusPipeline.Installer.exe"),
        ):
            env.pop(variable, None)
            if fixture_projects is None or project in fixture_projects:
                env[variable] = str(build_root / "build/bin" / project / "release" / name)
    process = subprocess.run(command, env=env, cwd=source_root, capture_output=True,
                             encoding="utf-8", errors="replace")
    verify_bundles(bundle_inputs)
    native_output = process.stdout + process.stderr
    (run_root / "native.log").write_bytes(native_output.encode())
    print(native_output, flush=True)
    if not report.exists():
        return {"status": "FAIL", "exitCode": process.returncode or 1, "reason": "missing_native_report", "command": command}
    xml = ET.parse(report).getroot()
    ns = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
    results = xml.findall("t:Results/t:UnitTestResult", ns)
    definitions = {item.attrib["id"]: item.find("t:TestMethod", ns).attrib["className"].split(",", 1)[0] + "." + item.find("t:TestMethod", ns).attrib["name"]
                   for item in xml.findall("t:TestDefinitions/t:UnitTest", ns)}
    actual = Counter(definitions[item.attrib["testId"]] for item in results)
    requested = [method] if isinstance(method, str) else list(method or [])
    excluded = list(EXTERNAL_STORAGE_METHODS) if group == "storage" and method is None else []
    classes = suite_classes(source_root, group)
    valid = bool(actual) and all(item.attrib["outcome"] == "Passed" for item in results)
    valid = valid and not actual.keys() & set(excluded)
    valid = valid and (set(actual) == set(requested) if requested else
        all(any(identity.startswith(owner + '.') for owner in classes) for identity in actual))
    valid = valid and process.returncode == 0 and len({item.attrib["testId"] for item in results}) == len(results)
    summary = xml.find("t:ResultSummary", ns)
    counters = xml.find("t:ResultSummary/t:Counters", ns)
    valid = valid and summary is not None and summary.get("outcome") in {"Completed", "Passed"} and counters is not None
    if counters is not None:
        valid = valid and all(counters.get(name) == str(len(results)) for name in ("total", "executed", "passed"))
        valid = valid and all(counters.get(name, "0") == "0" for name in
                              ("failed", "error", "timeout", "aborted", "inconclusive", "passedButRunAborted",
                               "notRunnable", "notExecuted", "disconnected", "inProgress", "pending"))
    return {"status": "PASS" if valid else "FAIL", "exitCode": 0 if valid else process.returncode or 1,
            "maintenanceBundleInputs": bundle_inputs,
            "command": command, "requestedMethods": requested, "actualMethods": dict(actual),
            "externalInputMethodsExcluded": excluded,
            "fixtureVolumeRoot": str(fixture_volume_root) if fixture_volume_root is not None else None,
            "fixtureVolumeRuntime": env.get("NEXUS_TEST_VOLUME_ROOT"),
            "inheritedPowerShellProcessExecutionPolicy": next((value for key, value in env.items()
                if key.casefold() == "psexecutionpolicypreference"), None),
            "actualCaseIds": [item.attrib["testName"] for item in results], "nativeReport": str(report),
            "nativeReportSha256": digest(report.read_bytes())}


def native_test_launcher(sdk, group, method):
    methods = [method] if isinstance(method, str) else method or []
    if group != "windows" and not set(methods).intersection({
        "NexusPipeline.StorageTests.HostRestartTests.RestartsSavedPort",
        "NexusPipeline.StorageTests.MaintenanceBinaryTests.ConsumesDeferredStartup",
        "NexusPipeline.StorageTests.MaintenanceBinaryTests.CommitsPreparedCandidate",
        "NexusPipeline.StorageTests.MaintenanceBinaryTests.RejectsUnconfirmedParentStop",
        "NexusPipeline.StorageTests.MaintenanceBinaryTests.AppliesPublishedArchive",
        "NexusPipeline.StorageTests.MaintenanceBinaryTests.RestoresPublishedPayload",
        "NexusPipeline.StorageTests.MaintenanceBinaryTests.RestoresDerivedPayload",
        "NexusPipeline.StorageTests.MaintenanceBinaryTests.RestoresFailedCandidate",
        "NexusPipeline.StorageTests.MaintenanceBinaryTests.ConsumesStartupUpdate",
        "NexusPipeline.StorageTests.InstalledUpdateTests.CommitsInstalledIdentity",
        "NexusPipeline.StorageTests.InstalledUpdateTests.RestoresInstalledIdentity",
        DESKTOP_MAINTENANCE_METHOD,
    }):
        return [sdk['path'], "vstest"]
    # The SDK's command forwarder creates a Job; startup-origin tests must observe the caller's real Job boundary.
    return [sdk['path'], "exec", str(Path(sdk['directory']) / VSTEST)]


class PythonResult(unittest.TextTestResult):
    def __init__(self, *args, **kwargs):
        super().__init__(*args, **kwargs)
        self.identities = []

    def startTest(self, test):
        super().startTest(test)
        self.identities.append(test.id())


def run_python(source_root, build_root, run_root, group, method, *, live_root):
    os.environ.pop("NEXUS_TEST_DESKTOP_BUNDLE", None)
    suite_directory = {"tooling": "tooling", "host-boundary": "integration"}[group]
    os.environ["NEXUS_TEST_ROOT"] = str(run_root / "runtime")
    os.environ["TEMP"] = str(run_root)
    os.environ["TMP"] = str(run_root)
    Path(os.environ["NEXUS_TEST_ROOT"]).mkdir()
    os.environ["NEXUS_TEST_HOST_EXE"] = str(build_root / "build/bin/NexusPipeline.Host/release/NexusPipeline.Host.exe")
    os.environ["NEXUS_TEST_BUILD_ROOT"] = str(build_root)
    os.environ["NEXUS_TEST_SOURCE_ROOT"] = str(live_root)
    os.environ["NEXUS_PROCESS_FIXTURE_EXE"] = str(build_root / "build/bin/OwnedWriter/release/OwnedWriter.exe")
    suite = unittest.defaultTestLoader.discover(str(source_root / "tests" / suite_directory))
    def cases(value):
        for item in value:
            if isinstance(item, unittest.TestSuite):
                yield from cases(item)
            else:
                yield item
    discovered = list(cases(suite))
    discovered_ids = [item.id() for item in discovered]
    if not discovered_ids or len(discovered_ids) != len(set(discovered_ids)):
        raise ValueError('Python discovery must select unique nonempty tests')
    preparations = {}
    for item in discovered:
        identity = item.id()
        method_name = identity.rsplit(".", 1)[-1]
        prepare = getattr(getattr(item, method_name, None), "prepare_inputs", None)
        if prepare is not None:
            preparations[identity] = prepare
    if method is not None:
        selected = [item for item in discovered if item.id() == method]
        if len(selected) != 1:
            raise ValueError("A Python method filter must match exactly one discovered test ID")
    else:
        selected = [item for item in discovered if item.id() not in preparations]
    if not selected:
        raise ValueError("Python selection must include at least one test")
    selected_ids = [item.id() for item in selected]
    scope = dict(selectedCaseIds=selected_ids, discoveredMethods=discovered_ids)
    if method is None and preparations:
        scope["deferredMethods"] = dict.fromkeys(preparations, "NOT_RUN")
    if method in preparations:
        try:
            inputs = preparations[method](source_root)
        except (OSError, ValueError) as error:
            status = "BLOCKED" if isinstance(error, FileNotFoundError) else "FAIL"
            print(f"ERROR: {error}", file=sys.stderr)
            return dict(status=status, exitCode=1, reason="test_inputs_failed", error=str(error),
                        actualCaseCount=0, actualMethods={}, preparation=dict(status=status, exitCode=1), **scope)
        selected[0].fixture_inputs = inputs
        scope["preparation"] = dict(status="PASS", exitCode=0, inputs=inputs)
    expected = dict.fromkeys(selected_ids, 1)
    expected_count = len(selected_ids)
    buffer = io.StringIO()
    result = unittest.TextTestRunner(stream=buffer, verbosity=2, resultclass=PythonResult).run(unittest.TestSuite(selected))
    native_output = buffer.getvalue()
    log = run_root / "native.log"
    log.write_bytes(native_output.encode())
    print(native_output, flush=True)
    actual = Counter(result.identities)
    valid = result.wasSuccessful() and result.testsRun == expected_count and not result.skipped and dict(actual) == expected
    return {"status": "PASS" if valid else "FAIL", "exitCode": 0 if valid else 1,
            "expectedCaseCount": expected_count, "actualCaseCount": result.testsRun,
            **scope, "actualMethods": dict(actual),
            "skipped": [test.id() for test, _ in result.skipped], "nativeReport": str(log),
            "nativeReportSha256": digest(log.read_bytes())}


PYTHON_GROUPS = {'tooling', 'host-boundary'}
DATA_CLASSES = {'DateFilterTests', 'RecordSummaryTests'}
DATA_ASSEMBLY = 'NexusPipeline.StorageDataTests'
METHOD_FIXTURES = {
    PLUGIN_ISOLATION_BROWSER_METHOD: ('NexusPipeline.Host',),
    'NexusPipeline.StorageTests.ActivationFailureTests.RestoresFailedUpgrade': ('ManagedExtension',),
    'NexusPipeline.StorageTests.OfflineRemovalTests.RemovesWithoutNetwork': (),
    'NexusPipeline.StorageTests.UpgradeRemoveTests.RejectsStableReplacement': (),
    'NexusPipeline.StorageTests.CatalogStoreTests.SeparatesChannelFloors': (),
    'NexusPipeline.StorageTests.ConfigurationSwapTests.KeepsFirstStoppedFingerprint': (),
    'NexusPipeline.StorageTests.ConfigurationSwapTests.RestoresPhysicalObjects': (),
    'NexusPipeline.StorageTests.ConfigurationSwapTests.ResumesStagedBackup': (),
    'NexusPipeline.StorageTests.JudgementFilesTests.RejectsIntroducedJunctions': (),
    'NexusPipeline.StorageTests.JudgementFilesTests.ScopesJavascriptFiles': (),
    'NexusPipeline.StorageTests.JudgementFilesTests.RejectsPhysicalAliases': (),
    'NexusPipeline.StorageTests.JudgementFilesTests.BoundsFileWrites': (),
    'NexusPipeline.StorageTests.MaintenanceBinaryTests.RestoresInterruptedExchangeAtStartup': (
        'NexusPipeline.Host', 'NexusPipeline.Maintenance', 'NexusPipeline.Launcher'),
    'NexusPipeline.StorageTests.InstallerExchangeTests.RecoversOwnedEntries': (),
    'NexusPipeline.StorageTests.PcStageTests.InstallsBeforeMain': ('OwnedWriter', 'TargetGame'),
    'NexusPipeline.StorageTests.AndroidRuntimeTests.OrdersDeviceCommands': ('OwnedWriter', 'AndroidTool'),
    'NexusPipeline.StorageTests.AndroidMuMuTests.BindsCurrentDiscovery': ('OwnedWriter', 'AndroidTool'),
    'NexusPipeline.StorageTests.LiveLogTests.BindsActiveRoles': ('OwnedWriter',),
    'NexusPipeline.StorageTests.FileLogTests.HonorsFileSelectors': ('OwnedWriter',),
    'NexusPipeline.StorageTests.LivePreviewTests.RunsRemotePreview': (
        'OwnedWriter', 'ManagedExtension', 'NexusPipeline.Host', 'NexusPipeline.Maintenance'),
    'NexusPipeline.StorageTests.RuntimeLayoutFlowTests.PublishesRunMediaAndNotifies': (
        'OwnedWriter', 'AndroidTool', 'NexusPipeline.Host'),
}


def suite_classes(source_root, group):
    classes = set()
    visited = set()

    def read(name):
        if not isinstance(name, str) or not re.fullmatch(r"[a-z]+(?:-[a-z]+)*", name) or name in visited:
            raise ValueError("Invalid or repeated native suite")
        visited.add(name)
        policy = json.loads((source_root / "tests/policy" / (name + ".json")).read_bytes())
        if policy.get("group") != name or set(policy) - {"group", "classes", "includes"}:
            raise ValueError("Unrecognized native suite")
        classes.update(policy.get("classes", []))
        for child in policy.get("includes", []):
            read(child)

    read(group)
    if not classes or any(not re.fullmatch(r"NexusPipeline\.[A-Za-z0-9_.+]+", value) for value in classes):
        raise ValueError("Empty or invalid native suite")
    return sorted(classes)


def suite_filter(root, group, method):
    if method is not None:
        methods = [method] if isinstance(method, str) else method
        return "|".join("FullyQualifiedName=" + identity for identity in methods)
    selected = suite_classes(root, group)
    selection = "|".join("FullyQualifiedName~" + owner + "." for owner in selected)
    if group == "storage":
        excluded = suite_classes(root, "storage-config-cross-volume")
        exclusion = "&".join(["FullyQualifiedName!~" + owner + "." for owner in excluded] +
                              ["FullyQualifiedName!=" + identity for identity in EXTERNAL_STORAGE_METHODS])
        selection = "(" + selection + ")&" + exclusion
    return selection


def assembly_for(identity):
    owner = identity.split('.')
    if len(owner) < 3 or not identity.startswith('NexusPipeline.'):
        raise ValueError('Native selection has no assembly owner')
    assembly = '.'.join(owner[:2])
    return DATA_ASSEMBLY if assembly == 'NexusPipeline.StorageTests' and owner[2] in DATA_CLASSES else assembly

def select_tests(root, group, methods):
    selected = list(methods or [])
    if group in PYTHON_GROUPS:
        if len(selected) > 1:
            raise ValueError('Python accepts one exact method ID')
        projects = []
        if group == 'host-boundary':
            projects = ['NexusPipeline.Host', 'OwnedWriter', 'TargetGame']
        return {'methods': selected, 'projects': projects, 'assemblies': [], 'python': True}
    classes = suite_classes(root, group)
    if group == "storage" and selected:
        for policy in sorted((root / "tests/policy").glob("storage-*.json")):
            if policy.stem != "storage-config-cross-volume":
                classes.extend(suite_classes(root, policy.stem))
        dedicated = suite_classes(root, "storage-config-cross-volume")
        classes = [owner for owner in classes if owner not in dedicated]
    if any(not any(identity.startswith(owner + '.') for owner in classes) for identity in selected):
        raise ValueError('Selected native method is outside this suite')
    chosen = selected or classes
    assemblies = sorted({assembly_for(identity) for identity in chosen})
    fixtures = None
    if selected and all(identity in METHOD_FIXTURES for identity in selected):
        fixtures = sorted({project for identity in selected for project in METHOD_FIXTURES[identity]})
        projects = assemblies + fixtures
    elif assemblies == [DATA_ASSEMBLY]:
        projects = [DATA_ASSEMBLY]
    else:
        projects = list(PROJECTS[group])
        if DATA_ASSEMBLY in assemblies:
            projects.append(DATA_ASSEMBLY)
        if group == 'windows':
            projects.extend(('NexusPipeline.Core', 'NexusPipeline.Extensibility'))
    return {'methods': chosen, 'projects': sorted(set(projects)), 'assemblies': assemblies, 'python': False,
            'fixtureProjects': fixtures}


STORAGE_GROUPS = ("storage", "storage-checkin", "storage-wal", "storage-startup", "storage-secrets",
                  "storage-settings", "storage-config-revisions", "storage-config-output", "storage-config-controller",
                  "storage-config-cross-volume", "storage-automation", "storage-judgement", "storage-file-logs",
                  "storage-execution", "storage-provider", "storage-android")
HOST_FIXTURES = ("OwnedWriter", "TargetGame", "NexusPipeline.Host")
PROJECTS = {name: ["NexusPipeline.StorageTests", *HOST_FIXTURES] for name in STORAGE_GROUPS}
PROJECTS.update(contracts=["NexusPipeline.ContractTests"], core=["NexusPipeline.CoreTests"],
                windows=["NexusPipeline.WindowsTests", *HOST_FIXTURES],
                **{"windows-secrets": ["NexusPipeline.WindowsTests"]})
for group in ("storage", "storage-execution", "storage-android"):
    PROJECTS[group].append("AndroidTool")
PROJECTS["storage"].extend(("ManagedExtension", "NexusPipeline.Maintenance", "NexusPipeline.Installer", "NexusPipeline.Launcher"))
PROJECTS["storage-settings"].append("NexusPipeline.Maintenance")  # MaintenanceBinaryFixture.CopyBuild


def binary_paths(binary_root, projects):
    for project in projects:
        directory = ordinary_path(binary_root / project / "release")
        if not directory.is_dir():
            raise ValueError(f"Missing native suite artifacts: {project}")
        for path, _ in sorted(tree_files(directory, excluded=())):
            yield path.relative_to(binary_root).as_posix(), path


def capture_binary_inputs(build_root, run_root, group, projects, *, verified_records):
    binary_root = build_root / "build/bin"
    selected = PROJECTS[group] if projects is None else projects
    files = dict(binary_paths(binary_root, selected))
    if verified_records is None:
        records = [dict(path=name, sizeBytes=path.stat().st_size, sha256=hash_file(path)) for name, path in files.items()]
    else:
        records = [row for row in verified_records if row["path"].startswith(tuple(name + "/release/" for name in selected))]
        if {row["path"] for row in records} != files.keys():
            raise ValueError("Native suite artifacts differ from the verified build")
    manifest = run_root / "application-binary-inputs.json"
    write_json(manifest, {"scope": "Application build artifacts; shared framework and OS identities are recorded separately",
                          "group": group, "projects": selected, "binaryRoot": str(binary_root), "files": records})
    return {"path": str(manifest), "sha256": digest(manifest.read_bytes()), "fileCount": len(records)}, records


def verify_binary_inputs(build_root, records, projects):
    selected = sorted({Path(record["path"]).parts[0] for record in records}) if projects is None else projects
    actual = dict(binary_paths(build_root / "build/bin", selected))
    if set(actual) != {record["path"] for record in records}:
        raise ValueError("Application artifact set changed during the native suite")
    for record in records:
        path = actual[record["path"]]
        if path.stat().st_size != record["sizeBytes"] or hash_file(path) != record["sha256"]:
            raise ValueError("Application binary input changed during the native suite")


def verify_png(raw):
    if len(raw) != 262144 or raw[:8] != b"\x89PNG\r\n\x1a\n":
        raise ValueError("Fixture PNG signature or size differs")
    position, names, compressed = 8, [], bytearray()
    while position < len(raw):
        length = struct.unpack_from(">I", raw, position)[0]
        kind = raw[position + 4:position + 8]
        data = raw[position + 8:position + 8 + length]
        expected = struct.unpack_from(">I", raw, position + 8 + length)[0]
        if zlib.crc32(kind + data) != expected: raise ValueError("Fixture PNG CRC differs")
        if kind == b"IHDR" and (struct.unpack_from(">II", data) != (64, 64) or data[8:] != bytes([8, 6, 0, 0, 0])):
            raise ValueError("Fixture PNG dimensions or color format differs")
        if kind == b"IDAT": compressed.extend(data)
        names.append(kind)
        position += length + 12
    if names != [b"IHDR", b"IDAT", b"npAD", b"IEND"] or position != len(raw): raise ValueError("Fixture PNG chunk structure differs")
    pixels = zlib.decompress(compressed)
    if len(pixels) != 64 * 257 or any(pixels[row * 257] != 0 for row in range(64)):
        raise ValueError("Fixture PNG pixel stream differs")


def verify_images(runtime, report):
    records = []
    for asset in report["assets"]:
        path = runtime / "blobs/content" / (asset["sha256"] + ".bin")
        raw = path.read_bytes()
        if hashlib.sha256(raw).hexdigest() != asset["sha256"] or len(raw) != asset["sizeBytes"]:
            raise ValueError("Immutable dataset image identity differs")
        verify_png(raw)
        records.append({"path": str(path), "sha256": asset["sha256"], "sizeBytes": len(raw)})
    if len(records) != 1000 or len({item["sha256"] for item in records}) != 1000:
        raise ValueError("Dataset must contain one thousand distinct images")
    return records


def run_experiment(root, build_root, output):
    run_id = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%S") + "-" + uuid.uuid4().hex[:8]
    run = external_directory(root, output) / run_id
    run.mkdir(parents=True)
    projects = ["OwnedWriter"]
    responsibilities = dict(lint="NOT_RUN", typecheck="NOT_RUN", test="NOT_RUN", build="NOT_RUN")
    receipt = dict(status="FAIL", exitCode=1, preparation="FAIL", responsibilities=responsibilities)
    started = time.monotonic()
    try:
        code = build_product(root, build_root, "test", projects, source=None, runtime_identifier=None, jobs=None)
        if code:
            receipt.update(exitCode=code, reason="Storage experiment fixture build failed")
            return code
        build_receipt = json.loads((build_root / "build-receipt.json").read_bytes())
        receipt.update(source=build_receipt["source"],
                       buildReceipt=str(build_root / "runs" / build_receipt["runId"] / "build-receipt.json"))
        binary_identity, binaries = capture_binary_inputs(build_root, run, "storage-experiment", projects, verified_records=None)
        runtime = run / "runtime"
        runtime.mkdir()
        fixture = build_root / "build/bin/OwnedWriter/release/OwnedWriter.exe"
        dataset = runtime / "dataset"
        report_path = dataset / "dataset-report.json"
        process_receipt = runtime / "owned-process.json"
        command = [str(fixture), "history-dataset-harness", str(dataset), str(report_path), str(process_receipt)]
        env = {**os.environ, "TEMP": str(runtime), "TMP": str(runtime), "NEXUS_TEST_ROOT": str(runtime), "PYTHONDONTWRITEBYTECODE": "1"}
        receipt.update(preparation="PASS", command=command)
        responsibilities["test"] = "FAIL"
        started = time.monotonic()
        process = subprocess.run(command, env=env, capture_output=True, encoding="utf-8", errors="replace", timeout=720)
        (run / "native.log").write_bytes((process.stdout + process.stderr).encode())
        print(process.stdout + process.stderr, flush=True)
        write_json(run / "command.json", {"command": command, "exitCode": process.returncode})
        if process.returncode: raise ValueError("Actual storage fixture exited unsuccessfully")
        report = json.loads(report_path.read_bytes())
        owned = json.loads(process_receipt.read_bytes())
        if report["status"] != "PASS" or [item["rows"] for item in report["stages"]] != [10000, 100000] or owned["status"] != "PASS":
            raise ValueError("Storage fixture did not complete all declared native stages")
        images = verify_images(dataset / "runtime", report)
        write_json(run / "image-byte-verification.json", {"status": "PASS", "decoder": "Independent Python PNG CRC/chunk/zlib verification", "images": images})
        verify_binary_inputs(build_root, binaries, projects=None)
        responsibilities["test"] = "PASS"
        receipt.update(status="PASS", exitCode=0, datasetReport=str(report_path), ownedProcessReceipt=str(process_receipt),
            applicationBinaryInputs={**binary_identity, "verifiedUnchangedAfterRun": True},
            scope="SQLite keyset history, synthetic PNG and consistent database/content snapshot experiment")
        return 0
    except (OSError, ValueError, KeyError, subprocess.TimeoutExpired) as error:
        receipt["reason"] = str(error)
        print(str(error), file=sys.stderr)
        return 1
    finally:
        receipt["elapsedSeconds"] = time.monotonic() - started
        write_json(run / "test-receipt.json", receipt)
        print(str(run / "test-receipt.json"), flush=True)


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
    raise SystemExit(main())
