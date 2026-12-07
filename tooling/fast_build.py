"""Assemble an incremental, unpacked NexusPipeline development application."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
from tempfile import NamedTemporaryFile
from time import monotonic
from uuid import uuid4

from artifact_lock import artifact_lock
from binary_inputs import hash_file
from ci_assets import desktop_archive
from desktop_archive import pack_application
from desktop_branding import brand_executable
from desktop_bundle import read_profile, runtime_files, safe_name
from dotnet_sdk import resolve_sdk, sdk_environment
from product_assembly import copy_file
from source_snapshot import digest, ordinary_path, tree_files, write_json


SKIPPED = dict.fromkeys(("versionGuard", "sourceChecks", "codeLint", "frontendLint",
    "frontendSyntax", "frontendTheme", "frontendBoundaries", "boundaries", "sdkSurface", "vueTsc",
    "singleFile", "readyToRun", "installer", "uninstaller", "maintenance", "storeDevelop", "storeStable"), "NOT_RUN")
BUILD_ROOT_FILES = ("global.json", "NuGet.Config", "Directory.Build.props", "Directory.Build.targets",
                    "Directory.Packages.props", ".editorconfig", ".globalconfig")
HOST_FIXTURES = ("tests/fixtures/InstallerTestPaths.cs", "tests/fixtures/HostUpdateTrust.cs",
                 "tests/fixtures/ExtensionTestTrust.cs")
IGNORED_SOURCE = {"bin", "obj", "dist", "node_modules", ".git"}


def read(path):
    path = ordinary_path(path)
    return json.loads(path.read_bytes()) if path.is_file() else None


def publish(path, value):
    temporary = ordinary_path(path.with_suffix(".pending"))
    write_json(temporary, value)
    temporary.replace(path)


def paths(root, excluded):
    root = ordinary_path(root)
    if root.is_dir():
        yield from (path for path, _ in tree_files(root, excluded=excluded))


def sources(root, directories, additional):
    return {path.relative_to(root).as_posix(): (path, [info.st_mtime_ns, info.st_size])
            for directory in (ordinary_path(root / name) for name in directories) if directory.is_dir()
            for path, info in tree_files(directory, excluded=IGNORED_SOURCE)} | {
                name: (root / name, stamp(ordinary_path(root / name))) for name in additional if (root / name).is_file()}


def stamp(path):
    info = path.stat()
    return [info.st_mtime_ns, info.st_size]


def fingerprint(files):
    return digest(json.dumps([(name, item[1]) for name, item in sorted(files.items())]).encode())


def command(args, cwd, env, log):
    log.parent.mkdir(parents=True, exist_ok=True)
    with log.open("wb") as stream:
        subprocess.run(args, cwd=cwd, env=env, stdout=stream, stderr=subprocess.STDOUT, check=True)


def replace_file(source, destination):
    source, destination = ordinary_path(source), ordinary_path(destination)
    info = source.stat()
    if destination.is_file():
        current = destination.stat()
        if (current.st_size, current.st_mtime_ns) == (info.st_size, info.st_mtime_ns):
            return
    destination.parent.mkdir(parents=True, exist_ok=True)
    with NamedTemporaryFile(dir=destination.parent, delete=False) as stream:
        temporary = Path(stream.name)
    try:
        shutil.copy2(source, temporary)
        temporary.replace(destination)
    finally:
        temporary.unlink(missing_ok=True)


def sync_files(directory, files, before):
    for name in sorted(set(before) - files.keys(), reverse=True):
        path = ordinary_path(directory / safe_name(name))
        path.unlink(missing_ok=True)
        parent = path.parent
        while parent != directory and parent.is_dir() and not any(parent.iterdir()):
            parent.rmdir()
            parent = parent.parent
    for name, origin in files.items():
        replace_file(origin, directory / safe_name(name))


def web(host, work, env, node, previous, *, force):
    inputs = sources(host, ("apps/web", "sdk/frontend/src"), ("apps/desktop/startup-content.css", "apps/desktop/nexuspipeline.ico"))
    signature = fingerprint(inputs)
    project = work / "apps/web"
    dist = project / "dist"
    if not force and signature == previous.get("signature") and (dist / "index.html").is_file():
        return dist, previous, "REUSED"
    sync_files(work, {name: item[0] for name, item in inputs.items()}, previous.get("files", []))
    dependencies = stamp(project / "package-lock.json")
    npm = Path(node).parent / "node_modules/npm/bin/npm-cli.js"
    vite = project / "node_modules/vite/bin/vite.js"
    if dependencies != previous.get("dependencies") or not vite.is_file():
        command([node, str(npm), "ci", "--ignore-scripts", "--no-audit", "--no-fund"], project, env, work / "npm.log")
    command([node, str(vite), "build"], project, env, work / "vite.log")
    if not (dist / "index.html").is_file():
        raise ValueError("Fast Web build did not produce its entry")
    return dist, dict(signature=signature, dependencies=dependencies, files=list(inputs)), "BUILT"


def managed(host, work, env, sdk, jobs, previous, *, force):
    candidates = {
        "Host": (("apps/host", "src", "sdk/dotnet", "contracts/schemas"), HOST_FIXTURES),
        "Launcher": (("apps/launcher",), ()),
    }
    state, binaries, runs = {}, {}, []
    for name, (folders, fixtures) in candidates.items():
        project = host / "apps" / name.lower() / f"NexusPipeline.{name}.csproj"
        paths_by_name = sources(host, folders, (*BUILD_ROOT_FILES, *fixtures, "apps/desktop/nexuspipeline.ico"))
        identity = digest(json.dumps((fingerprint(paths_by_name), sdk, stamp(Path(__file__)))).encode())
        binary = work / name / "bin"
        locks = work / name / "locks"
        executable = binary / f"NexusPipeline.{name}.exe"
        if force or identity != previous.get(name) or not executable.is_file():
            locks.mkdir(parents=True, exist_ok=True)
            command([sdk["path"], "build", str(project), "-c", "Release", "-r", "win-x64", "--no-self-contained", "--nologo",
                     f"-m:{jobs}", "--output", str(binary), f"-p:NexusArtifactsRoot={work / name / 'artifacts'}",
                     f"-p:NexusLockOutputRoot={locks}", "-p:RestoreLockedMode=false",
                     f"-p:NexusPackagesRoot={env['NUGET_PACKAGES']}", "-p:NexusTestHost=true", "-p:NexusFastBuild=true",
                     "-p:NexusRequireAdministrator=true", "-p:PublishSingleFile=false", "-p:PublishReadyToRun=false"],
                    host, env, work / name / "build.log")
            runs.append(name)
        state[name], binaries[name] = identity, binary
    return binaries, state, runs


def electron(host, slot, supplied_archive, *, force):
    lock_path = host / "apps/desktop/runtime-lock.json"
    pin = read(lock_path)
    profile = read_profile(host)
    icon = host / "apps/desktop/nexuspipeline.ico"
    key = digest(json.dumps([pin, profile, stamp(icon), stamp(host / "tooling/desktop_branding.py")]).encode())
    runtime = slot / "cache/electron" / key
    receipt = runtime / "inventory.json"
    members = read(receipt)
    if members is None or not all(ordinary_path(runtime / name).is_file() for name in members):
        archive = supplied_archive or desktop_archive(host, slot / "cache/downloads")
        if archive.stat().st_size != pin["sizeBytes"] or hash_file(archive) != pin["sha256"]:
            raise ValueError("Fast Electron archive differs from its pinned runtime")
        payload = runtime_files(archive, profile)
        image = "NexusPipeline.Desktop.exe"
        marker, _ = brand_executable(payload[image][0], icon.read_bytes(), slot / "cache/electron-branding")
        payload[image] = (marker, "electron-runtime")
        for name, (content, _) in payload.items():
            target = ordinary_path(runtime / name)
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(content)
        members = sorted(payload)
        publish(receipt, members)
    source = fingerprint(sources(host, ("apps/desktop", "tooling/desktop-tools"), ("tooling/desktop_archive.py",)))
    asar_state = slot / "cache/desktop-asar.json"
    prior = read(asar_state) or {}
    app = Path(prior["path"]) if prior.get("source") == source and not force else None
    if app is None or not ordinary_path(app).is_file():
        app, _ = pack_application(host, slot / "cache/desktop-work", slot / "cache/npm")
        publish(asar_state, dict(source=source, path=str(app)))
    files = {"resources/desktop/" + name: runtime / name for name in members}
    files["resources/desktop/resources/app.asar"] = app
    return files


def application(slot, desktop, binaries, web_root, plugins, previous_stamps):
    app = ordinary_path(slot / "app")
    assembly = app / "assembly.json"
    previous = read(assembly) or {"files": []}
    host_bin = binaries["Host"]
    launcher = binaries["Launcher"]
    files = {path.relative_to(host_bin).as_posix(): path for path in paths(host_bin, ())
             if path.relative_to(host_bin).parts[0] == "runtimes" or path.suffix in {".dll", ".json", ".exe"}}
    files["NexusPipeline.exe"] = files.pop("NexusPipeline.Host.exe")
    files.update(desktop)
    for path in paths(launcher, ()):
        if path.suffix != ".pdb":
            files["resources/desktop/" + path.relative_to(launcher).as_posix()] = path
    files.update(("resources/web/" + path.relative_to(web_root).as_posix(), path) for path in paths(web_root, ()))
    files.update(("resources/fast-plugins/" + path.relative_to(plugins).as_posix(), path) for path in paths(plugins, ()))
    owned = {row["path"]: row for row in previous["files"]}
    unmanaged = {path.relative_to(app).as_posix() for path in paths(app, ())} - owned.keys() - {"assembly.json"}
    if unmanaged:
        raise ValueError("Fast application contains unowned files: " + ", ".join(sorted(unmanaged)))
    sync_files(app, files, owned)
    rows, stamps = [], {}
    for name in sorted(files):
        path = ordinary_path(app / name)
        current = stamps[name] = stamp(path)
        prior = owned.get(name)
        rows.append(prior if prior and current == previous_stamps.get(name) and prior["sizeBytes"] == current[1]
                    else dict(path=name, sizeBytes=current[1], sha256=hash_file(path)))
    value = dict(format="nexus.fast.assembly", version=1, profile="fast", status="PASS_FAST_ASSEMBLED",
                 checks=SKIPPED, files=rows)
    if previous != value:
        publish(assembly, value)
    return app, rows, stamps


def deployment_candidate(slot, app, rows):
    candidate = ordinary_path(slot / "candidates" / uuid4().hex[:12])
    payload = candidate / "release-payload"
    assembly = app / "assembly.json"
    source_rows = [*rows, dict(path="assembly.json", sizeBytes=assembly.stat().st_size, sha256=hash_file(assembly))]
    for row in source_rows:
        name = safe_name(row["path"])
        target = ordinary_path(payload / name)
        target.parent.mkdir(parents=True, exist_ok=True)
        immutable_slot = None if name.startswith("resources/fast-plugins/") else slot
        copy_file(app / name, target, row, immutable_slot=immutable_slot)
    return candidate, [dict(row, path="release-payload/" + row["path"]) for row in source_rows]


def run_fast(args, host, partner, slot, output, *, started):
    with artifact_lock(slot):
        slot.mkdir(parents=True, exist_ok=True)
        owner_path = slot / "owner.json"
        owner = dict(format="nexus.fast.slot", version=1, host=str(host), plugins=str(partner))
        if (read(owner_path) or owner) != owner or (not owner_path.exists() and any(slot.iterdir())):
            raise ValueError("Fast slot has a different source owner")
        publish(owner_path, owner)
        output.mkdir(parents=True, exist_ok=True)
        report = dict(format="nexus.build.summary", version=1, status="RUNNING", mode="fast", slot=str(slot),
                      jobs=args.jobs, checks=SKIPPED, timings={}, nodes={})
        def save(status):
            report.update(status=status, wallSeconds=monotonic() - started)
            publish(output / "summary.json", report)
            if output != slot:
                publish(slot / "summary.json", report)
        timings = report["timings"]
        phase = "startup"
        stage_start = started
        try:
            state_path = slot / "inputs.json"
            state = read(state_path) or {}
            env = dict(os.environ)
            env.setdefault("NUGET_PACKAGES", str(slot / "cache/nuget"))
            env["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false"
            sdk = resolve_sdk(host, env, metadata_only=True)
            env = sdk_environment(env, sdk)
            node = str(Path(shutil.which("node") or "").resolve(strict=True))
            if not Path(node).is_file():
                raise ValueError("Node is required for fast asset builds")
            timings[phase] = monotonic() - stage_start
            phase, stage_start = "hostWeb", monotonic()
            web_root, web_state, status = web(host, slot / "web", env, node, state.get("web", {}), force=args.force)
            state["web"] = web_state
            publish(state_path, state)
            report["nodes"][phase] = dict(status=status)
            timings[phase] = monotonic() - stage_start
            phase, stage_start = "hostCSharp", monotonic()
            managed_outputs, managed_state, builds = managed(host, slot / "dotnet", env, sdk, args.jobs,
                                                            state.get("managed", {}), force=args.force)
            state["managed"] = managed_state
            publish(state_path, state)
            report["nodes"][phase] = dict(status="BUILT" if builds else "REUSED", buildCount=len(builds), projects=builds)
            timings[phase] = monotonic() - stage_start
            phase, stage_start = "plugins", monotonic()
            plugin_work = slot / "cache/plugins"
            plugin_payload = slot / "plugins"
            extra = ["--maa-archive", str(args.maa_archive)] if args.maa_archive is not None else []
            command([sys.executable, "-B", str(partner / "tooling/fast_build_plugins.py"), "--host", str(host),
                     "--output", str(plugin_work), "--payload", str(plugin_payload), "--node", node, "--dotnet", sdk["path"],
                     "--sdk", str(managed_outputs["Host"] / "NexusPipeline.Extensibility.dll"), "--jobs", str(args.jobs), *extra],
                    partner, env, slot / "plugins.log")
            report["nodes"][phase] = read(plugin_work / "summary.json")
            timings[phase] = monotonic() - stage_start
            phase, stage_start = "desktop", monotonic()
            desktop = electron(host, slot, args.electron_archive, force=args.force)
            timings[phase] = monotonic() - stage_start
            phase, stage_start = "assembly", monotonic()
            app, files, state["assembly"] = application(slot, desktop, managed_outputs, web_root, plugin_payload,
                                                        state.get("assembly", {}))
            publish(state_path, state)
            report["nodes"][phase] = dict(status="PASS_FAST_ASSEMBLED", application=str(app), files=files)
            if getattr(args, "stage_deploy", False):
                candidate, inventory = deployment_candidate(slot, app, files)
                report["nodes"][phase].update(candidateRoot=str(candidate), candidateFiles=inventory)
            timings[phase] = monotonic() - stage_start
            save("PASS")
        except (OSError, RuntimeError, ValueError, subprocess.SubprocessError) as error:
            timings[phase] = monotonic() - stage_start
            report.update(failedPhase=phase, error=str(error))
            save("FAIL")
            raise
        print(f"PASS fast {report['wallSeconds']:.2f}s  {output / 'summary.json'}", flush=True)
        return report


def main():
    from orchestrate_build import parse, run_build
    return int(run_build(parse(["--mode", "fast", *sys.argv[1:]]), signing_key=None)["status"] != "PASS")


if __name__ == "__main__":
    raise SystemExit(main())
