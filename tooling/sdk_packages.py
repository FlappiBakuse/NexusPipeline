"""Build source-bound SDK packages, compile consumers and optionally test lifecycle behavior."""
from datetime import datetime, timezone
import json
from pathlib import Path
import re
import shutil
import subprocess
import sys
import time
import zipfile

from build_product import build_environment
from contract_checks import check_contracts
from contract_codegen import public_contract_files
from sdk_workspace import records, synchronize
from source_snapshot import digest, source_files, write_json, ordinary_path
from dotnet_sdk import resolve_sdk, sdk_environment, sdk_key
from binary_inputs import hash_file, read_build_binaries


def require_build(root, build):
    receipt_path = build / "build-receipt.json"
    receipt = json.loads(receipt_path.read_bytes())
    if receipt["profile"] not in {"production", "test"} or receipt["exitCode"] != 0:
        raise ValueError("SDK packages require a successful current Host build")
    if "NexusPipeline.Extensibility" not in receipt.get("componentInputs", {}).get("projectNames", []):
        raise ValueError("SDK packages require the current compiled SDK")
    source = receipt["source"]
    manifest = Path(source["sourceManifestPath"])
    if digest(manifest.read_bytes()) != source["sourceSnapshotHash"]:
        raise ValueError("SDK producer source manifest changed")
    expected = json.loads(manifest.read_bytes())["files"]
    if source_files(root, contents=None) != expected:
        raise ValueError("Current Host sources differ from the SDK producer build")
    frozen = Path(source["exportRoot"])
    for item in expected:
        data = (frozen / item["path"]).read_bytes()
        if len(data) != item["sizeBytes"] or digest(data) != item["sha256"]:
            raise ValueError("SDK producer export changed")
    return receipt, frozen, expected


def compile_inputs(build, producer, host_records, consumer_records, sdk, node, contracts):
    names = {"Directory.Build.props", "Directory.Build.targets", "global.json", "NuGet.Config",
             "tooling/sdk_packages.py", "tooling/sdk_pack.targets", "tooling/sdk_workspace.py", "tooling/contract_codegen.py"}
    files = [row for row in host_records if row["path"] in names or row["path"].startswith(("sdk/", "contracts/"))]
    binary = build / "build/bin/NexusPipeline.Extensibility/release/NexusPipeline.Extensibility.dll"
    assembly = next(row for row in read_build_binaries(producer) if row["path"] ==
                    "NexusPipeline.Extensibility/release/NexusPipeline.Extensibility.dll")
    if binary.stat().st_size != assembly["sizeBytes"] or hash_file(binary) != assembly["sha256"]:
        raise ValueError("SDK compile binary changed")
    npm = Path(node).parent / "node_modules/npm/bin/npm-cli.js"
    if not npm.is_file():
        npm = Path(shutil.which("npm") or "").resolve(strict=True)
    value = dict(files=files, contracts={name: digest(data) for name, data in contracts.items()},
                 consumers=consumer_records, profile=producer["profile"], dotnet=sdk,
                 assembly=assembly, node=hash_file(Path(node)), npm=hash_file(npm),
                 python=hash_file(Path(sys.executable)), context=producer["componentInputs"]["context"])
    return digest(json.dumps(value, sort_keys=True).encode())


def reusable_sdk(output, signature):
    current = output / "sdk-consumers-current.json"
    if not current.is_file():
        return None
    pointer = json.loads(current.read_bytes())
    if pointer.get("compileInputs") != signature or pointer.get("validationMode") != "compile-only":
        return None
    original = ordinary_path(pointer["receipt"]).resolve(strict=True)
    if original.parent.parent.parent != output or original.name != "sdk-consumer-receipt.json":
        raise ValueError("SDK proof leaves its package slot")
    saved = json.loads(original.read_bytes())
    if pointer != {"receipt": str(original), **saved} or saved["status"] != "PASS":
        raise ValueError("Original SDK compile-only evidence changed")
    for item in saved["packages"] + saved["consumerArtifacts"] + [
            dict(path=entry["nativeLog"], sha256=entry["nativeLogSha256"]) for entry in saved["commands"]]:
        path = ordinary_path(item["path"]).resolve(strict=True)
        if output not in path.parents or hash_file(path) != item["sha256"] or (
                "sizeBytes" in item and path.stat().st_size != item["sizeBytes"]):
            raise ValueError("Cached SDK package or independent consumer evidence changed")
    return original, saved


def build_sdk(root, build, consumers, output, cache, compile_only):
    root, build, consumers, output, cache = [ordinary_path(path).resolve() for path in (root, build, consumers, output, cache)]
    for target in (build, output, cache):
        if any(source == target or source in target.parents or target in source.parents for source in (root, consumers)):
            raise ValueError("SDK build, package and cache roots must be outside source inputs")
        if any(path.is_symlink() or path.is_junction() for path in (target, *target.parents)):
            raise ValueError("SDK output root crosses a link")
    receipt, frozen, host_records = require_build(root, build)
    fingerprint = json.loads((frozen / "contracts/fingerprint.json").read_bytes())["contractFingerprint"]
    run_root = output / "runs" / datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%S%fZ")
    temporary = run_root / "tmp"
    environment = build_environment(build)
    sdk = resolve_sdk(frozen, environment)
    if sdk != receipt['componentInputs']['context']['dotnet']:
        raise ValueError('SDK packaging requires the same resolved SDK as the compiled inputs')
    env = sdk_environment(environment, sdk)
    node = shutil.which('node')
    if not node or not shutil.which('git'):
        raise ValueError("SDK packaging requires node, dotnet and git")
    env.update(TEMP=str(temporary), TMP=str(temporary))
    env.setdefault("npm_config_cache", str(cache / "npm"))
    commands = []
    responsibilities = dict(lint="NOT_RUN", typecheck="NOT_RUN", test="NOT_RUN", build="NOT_RUN")
    validation_mode = "compile-only" if compile_only else "lifecycle"
    stage = None

    def run(command, cwd, label, additions):
        if command[0] == "npm":
            npm = shutil.which("npm")
            if not npm:
                raise ValueError("npm is unavailable")
            command = [node, str(Path(npm).parent / "node_modules/npm/bin/npm-cli.js"), *command[1:]]
        started = time.monotonic()
        result = subprocess.run(command, cwd=cwd, env={**env, **(additions or {})}, capture_output=True,
                                encoding="utf-8", errors="replace", timeout=180)
        log = run_root / (label + ".log")
        log.write_bytes((result.stdout + result.stderr).encode())
        commands.append({"command": command, "cwd": str(cwd), "exitCode": result.returncode,
                         "elapsedSeconds": time.monotonic() - started, "nativeLog": str(log), "nativeLogSha256": digest(log.read_bytes())})
        write_json(run_root / "commands.json", commands)
        if result.returncode:
            raise ValueError("SDK step failed: " + label + "; see " + str(log))
        return result.stdout

    try:
        consumer_records = {kind: records(consumers / kind) for kind in ("dotnet", "frontend")}
        check_contracts(frozen)
        staged_contracts = public_contract_files(frozen)
        signature = compile_inputs(build, receipt, host_records, consumer_records, sdk, node,
                                   staged_contracts) if compile_only else None
        reused = reusable_sdk(output, signature) if compile_only else None
        if reused:
            original, saved = reused
            build_sha256 = hash_file(build / "build-receipt.json")
            if saved["hostSource"] == receipt["source"] and saved["hostBuildReceiptSha256"] == build_sha256:
                return dict(status="PASS", contractFingerprint=fingerprint, receipt=str(original), reused=True)
            result = dict(saved, hostSource=receipt["source"], hostBuildReceiptSha256=build_sha256,
                          reusedCompilation=dict(path=str(original), sha256=hash_file(original)))
            return save_sdk(output, run_root, result, reused=True)
        packages = run_root / "packages"
        packages.mkdir(parents=True)
        temporary.mkdir()
        stage = "build"
        stage_contracts = run_root / "sdk-public-contracts"
        for relative, data in staged_contracts.items():
            target = stage_contracts / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)
        run([sdk['path'], "pack", str(frozen / "sdk/dotnet/NexusPipeline.Extensibility.csproj"), "--no-build", "--no-restore",
             "--configuration", "Release", "--output", str(packages), f"-p:NexusArtifactsRoot={build / 'build'}",
             f'-p:NexusSdkKey={sdk_key(sdk)}', '-p:DeterministicTimestamp=2000-01-01T00:00:00Z',
             f"-p:NexusPublicContractsDir={stage_contracts}",
             f"-p:CustomAfterMicrosoftCommonTargets={frozen / 'tooling/sdk_pack.targets'}",
             f"-p:NexusPackagesRoot={env['NUGET_PACKAGES']}"], frozen, "dotnet-pack", additions=None)
        nupkg = packages / "NexusPipeline.Extensibility.0.1.0.nupkg"
        with zipfile.ZipFile(nupkg) as archive:
            assembly = archive.read("lib/net10.0/NexusPipeline.Extensibility.dll")
            if assembly != (build / "build/bin/NexusPipeline.Extensibility/release/NexusPipeline.Extensibility.dll").read_bytes():
                raise ValueError("Packed SDK differs from the built assembly")
            public = {name: archive.read(name) for name in archive.namelist() if name.startswith("contracts/") and not name.endswith("/")}
            expected = {"contracts/" + relative: data for relative, data in staged_contracts.items()}
            if public != expected:
                raise ValueError("Packed public SDK contracts differ from the exact producer closure")
        dotnet = output / "dotnet/source"
        stage = "typecheck"
        synchronize(consumers / "dotnet", dotnet, output / "workspace-locks/dotnet.json")
        run([sdk['path'], "build", str(dotnet / "ProtocolConsumer.csproj"), "-m:1", "--disable-build-servers",
             "-p:UseArtifactsOutput=true", f"-p:ArtifactsPath={output / 'dotnet/build'}",
             f"-p:BaseIntermediateOutputPath={output / 'dotnet/build/obj' / sdk_key(sdk)}/",
             f"-p:RestorePackagesPath={output / 'dotnet/packages' / digest(nupkg.read_bytes())}", f"-p:RestoreSources={packages}"], frozen, "dotnet-consumer-build", additions=None)
        binary = output / "dotnet/build/bin/ProtocolConsumer/debug"
        if (binary / "NexusPipeline.Extensibility.dll").read_bytes() != assembly:
            raise ValueError("Independent consumer loaded a stale same-version SDK")
        frontend = output / "frontend-sdk"
        stage = "build"
        synchronize(frozen / "sdk/frontend", frontend, output / "workspace-locks/sdk-frontend.json")
        if not (frontend / "node_modules/typescript/lib/typescript.js").is_file():
            run(["npm", "ci", "--ignore-scripts", "--no-audit", "--no-fund"], frontend, "frontend-dependencies", additions=None)
        compiler = frontend / "node_modules/typescript/lib/typescript.js"
        if json.loads((frontend / "node_modules/typescript/package.json").read_bytes())["version"] != "5.9.3":
            raise ValueError("SDK TypeScript compiler differs from its explicit pin")
        run(["npm", "run", "build"], frontend, "frontend-build", {"NEXUS_SDK_SOURCE_ROOT": str(frozen)})
        run(["npm", "pack", "--ignore-scripts", "--pack-destination", str(packages)], frontend, "frontend-pack", additions=None)
        tar = packages / "nexuspipeline-extension-sdk-0.1.0.tgz"
        immutable = tar.with_name("nexuspipeline-extension-sdk-0.1.0-" + digest(tar.read_bytes()) + ".tgz")
        tar.rename(immutable)
        responsibilities["build"] = "PASS"
        web = output / "frontend-consumer"
        stage = "typecheck"
        synchronize(consumers / "frontend", web, output / "workspace-locks/frontend-consumer.json")
        run(["npm", "install", "--no-save", "--package-lock=false", "--ignore-scripts", "--no-audit", "--no-fund", str(immutable)], web, "frontend-consumer-package", additions=None)
        run([node, str(frontend / "node_modules/typescript/bin/tsc"), "--strict", "--module", "NodeNext", "--moduleResolution", "NodeNext",
             "--target", "ES2023", "--outDir", "dist", "consumer.ts"], web, "frontend-consumer-build", additions=None)
        emitted = {path.relative_to(frontend / "dist").as_posix(): digest(path.read_bytes()) for path in (frontend / "dist").rglob("*") if path.is_file()}
        installed = web / "node_modules/@nexuspipeline/extension-sdk/dist"
        if emitted != {path.relative_to(installed).as_posix(): digest(path.read_bytes()) for path in installed.rglob("*") if path.is_file()}:
            raise ValueError("Installed frontend SDK differs from the built artifact")
        responsibilities["typecheck"] = "PASS"
        if not compile_only:
            stage = "test"
            lifecycle = run([node, "--test", "--test-reporter=tap", str(frozen / "tests/contracts/frontend-scope.test.mjs")], frozen,
                            "frontend-lifecycle", {"NEXUS_SDK_ENTRY": str(frontend / "dist/index.js")})
            totals = dict(re.findall(r"^# (tests|pass|fail) (\d+)$", lifecycle, re.MULTILINE))
            if totals.get("tests", "0") == "0" or totals.get("pass") != totals["tests"] or totals.get("fail") != "0":
                raise ValueError("SDK lifecycle tests are missing, incomplete or failed")
            responsibilities["test"] = "PASS"
        stage = None
        if source_files(root, contents=None) != host_records or any(records(consumers / kind) != consumer_records[kind] for kind in consumer_records):
            raise ValueError("SDK producer or consumer source inputs changed during packaging")
        result = {"status": "PASS", "scope": "Current packaged SDK and independent compiled consumers; no plugin business qualification",
                  "validationMode": validation_mode, "runtimeConsumers": "NOT_RUN",
                  "lifecycle": responsibilities["test"], "responsibilities": responsibilities,
                  "contractFingerprint": fingerprint, "hostSource": receipt["source"], "dotnet": sdk,
                  "hostBuildReceiptSha256": digest((build / "build-receipt.json").read_bytes()),
                  "commands": commands, "consumerInputs": consumer_records, "consumerRoot": str(consumers), "frontendSourceRoot": str(frozen),
                  "frontendApiDescriptorSha256": digest((frozen / "contracts/sdk-frontend-api.json").read_bytes()), "frontendCompilerSha256": digest(compiler.read_bytes()),
                  "packages": [{"path": str(path), "sha256": digest(path.read_bytes()), "sizeBytes": path.stat().st_size} for path in (nupkg, immutable)]}
        if compile_only:
            artifacts = [binary / "ProtocolConsumer.dll", *sorted((web / "dist").rglob("*.js"))]
            result.update(compileInputs=signature, consumerArtifacts=[
                dict(path=str(path), sizeBytes=path.stat().st_size, sha256=hash_file(path)) for path in artifacts])
        return save_sdk(output, run_root, result, reused=False)
    except Exception as failure:
        if stage is not None:
            responsibilities[stage] = "FAIL"
        write_json(run_root / "sdk-consumer-receipt.json", {"status": "FAIL", "error": str(failure), "hostSource": receipt["source"],
            "commands": commands, "validationMode": validation_mode, "runtimeConsumers": "NOT_RUN",
            "lifecycle": responsibilities["test"], "responsibilities": responsibilities})
        raise


def save_sdk(output, run_root, result, *, reused):
    original = run_root / "sdk-consumer-receipt.json"
    write_json(original, result)
    write_json(output / "sdk-consumers-current.json", {"receipt": str(original), **result})
    return dict(status="PASS", contractFingerprint=result["contractFingerprint"], receipt=str(original), reused=reused)
