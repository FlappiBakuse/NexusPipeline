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
from contract_codegen import public_contract_files
from source_snapshot import digest, external_directory, manifest_records, source_files, verify_export, write_json, ordinary_path
from build_product import resolve_sdk, sdk_environment, sdk_key
from source_snapshot import hash_file
from source_snapshot import digest, write_json


def require_build(root, build):
    receipt = json.loads((build / "build-receipt.json").read_bytes())
    if receipt["status"] != "PASS" or receipt["exitCode"]:
        raise ValueError("SDK packages require a successful Host build")
    if "NexusPipeline.Extensibility" not in receipt["componentInputs"]["projectNames"]:
        raise ValueError("SDK packages require the current compiled SDK")
    source = receipt["source"]
    records = manifest_records(source)
    frozen = ordinary_path(source["exportRoot"]).resolve(strict=True)
    if frozen != build / "source" or source_files(root, contents=None) != records:
        raise ValueError("Current Host sources differ from the SDK producer build")
    verify_export(frozen, records)
    return receipt, frozen, records


def build_sdk(root, build, consumers, output, cache, compile_only):
    root, build, consumers, output, cache = [ordinary_path(path).resolve() for path in (root, build, consumers, output, cache)]
    for target in (build, output, cache):
        external_directory(consumers, external_directory(root, target))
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
    if not node:
        raise ValueError("Node is required for SDK packaging")
    env.update(TEMP=str(temporary), TMP=str(temporary))
    env.setdefault("npm_config_cache", str(cache / "npm"))
    commands = []
    responsibilities = dict(lint="NOT_RUN", typecheck="NOT_RUN", test="NOT_RUN", build="NOT_RUN")
    validation_mode = "compile-only" if compile_only else "lifecycle"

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
        staged_contracts = public_contract_files(frozen)
        packages = run_root / "packages"
        packages.mkdir(parents=True)
        temporary.mkdir()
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
        synchronize(consumers / "dotnet", dotnet, output / "workspace-locks/dotnet.json")
        run([sdk['path'], "build", str(dotnet / "ProtocolConsumer.csproj"), "-m:1", "--disable-build-servers",
             "-p:UseArtifactsOutput=true", f"-p:ArtifactsPath={output / 'dotnet/build'}",
             f"-p:BaseIntermediateOutputPath={output / 'dotnet/build/obj' / sdk_key(sdk)}/",
             f"-p:RestorePackagesPath={output / 'dotnet/packages' / digest(nupkg.read_bytes())}", f"-p:RestoreSources={packages}"], frozen, "dotnet-consumer-build", additions=None)
        binary = output / "dotnet/build/bin/ProtocolConsumer/debug"
        if (binary / "NexusPipeline.Extensibility.dll").read_bytes() != assembly:
            raise ValueError("Independent consumer loaded a stale same-version SDK")
        frontend = output / "frontend-sdk"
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
            result.update(consumerArtifacts=[
                dict(path=str(path), sizeBytes=path.stat().st_size, sha256=hash_file(path)) for path in artifacts])
        original = run_root / "sdk-consumer-receipt.json"
        write_json(original, result)
        write_json(output / "sdk-consumers-current.json", dict(result, receipt=str(original)))
        return dict(status="PASS", contractFingerprint=fingerprint, receipt=str(original), reused=False)
    except Exception as failure:
        write_json(run_root / "sdk-consumer-receipt.json", {"status": "FAIL", "error": str(failure), "hostSource": receipt["source"],
            "commands": commands, "validationMode": validation_mode, "runtimeConsumers": "NOT_RUN",
            "lifecycle": responsibilities["test"], "responsibilities": responsibilities})
        raise


OUTPUTS = {"node_modules", "dist", "bin", "obj", ".git"}


def records(root):
    root = Path(root).resolve(strict=True)
    result = []
    pending = [root]
    while pending:
        directory = pending.pop()
        for path in sorted(directory.iterdir()):
            if path.name in OUTPUTS:
                continue
            if path.is_symlink() or path.is_junction():
                raise ValueError("SDK source workspace contains a link")
            if path.is_dir():
                pending.append(path)
            elif path.is_file():
                data = path.read_bytes()
                result.append({"path": path.relative_to(root).as_posix(), "sizeBytes": len(data), "sha256": digest(data)})
    if len(result) > 128 or sum(item["sizeBytes"] for item in result) > 8 * 1024 * 1024:
        raise ValueError("SDK workspace source budget exceeded")
    return sorted(result, key=lambda item: item["path"])


def synchronize(source, target, ownership):
    source = Path(source).resolve(strict=True)
    target = Path(target).resolve()
    ownership = Path(ownership).resolve()
    if source == target or source in target.parents or target in source.parents or ownership == target or target in ownership.parents:
        raise ValueError("SDK source and output ownership must be disjoint")
    for path in (source, target, ownership):
        if any(parent.is_symlink() or parent.is_junction() for parent in (path, *path.parents)):
            raise ValueError("SDK workspace crosses a link")
    incoming = records(source)
    if not incoming:
        raise ValueError("SDK workspace source cannot be empty")
    existing = records(target) if target.exists() else []
    if ownership.exists():
        previous = json.loads(ownership.read_bytes())
        if previous["target"] != str(target) or existing != previous["records"]:
            raise ValueError("SDK workspace contains changed or unowned source bytes")
    elif existing and existing != incoming:
        raise ValueError("Existing SDK workspace cannot be adopted without exact incoming bytes")
    current = {item["path"] for item in incoming}
    for item in existing:
        if item["path"] not in current:
            path = (target / item["path"]).resolve(strict=True)
            if target not in path.parents:
                raise ValueError("SDK source removal leaves the owned workspace")
            path.unlink()
    for item in incoming:
        data = (source / item["path"]).read_bytes()
        if digest(data) != item["sha256"]:
            raise ValueError("SDK source changed while synchronizing")
        destination = target / item["path"]
        destination.parent.mkdir(parents=True, exist_ok=True)
        if not destination.exists() or destination.read_bytes() != data:
            destination.write_bytes(data)
    write_json(ownership, {"target": str(target), "records": incoming})
    return incoming
