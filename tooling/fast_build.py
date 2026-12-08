"""Build the incremental unpacked application used for local iteration."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
from time import monotonic
from uuid import uuid4

from artifact_lock import artifact_lock
from source_snapshot import hash_file
from build_product import fast_managed as managed
from desktop_bundle import fast_desktop, safe_name
from build_product import resolve_sdk, sdk_environment
from product_assembly import copy_file
from source_snapshot import ordinary_path, sync_owned_files as sync_files, tree_files
from web_build import fast_web

SKIPPED = dict.fromkeys(("versionGuard", "sourceChecks", "codeLint", "frontendLint",
    "frontendSyntax", "frontendTheme", "frontendBoundaries", "boundaries", "sdkSurface", "vueTsc",
    "singleFile", "readyToRun", "installer", "uninstaller", "maintenance", "storeDevelop", "storeStable"), "NOT_RUN")


def read(path):
    return json.loads(ordinary_path(path).read_bytes()) if path.is_file() else None


def files_at(root):
    return {path.relative_to(root).as_posix(): path for path, _ in tree_files(root, excluded=())} if root.is_dir() else {}


def stamp(path):
    info = path.stat()
    return [info.st_mtime_ns, info.st_size]


def command(args, cwd, env, log):
    log.parent.mkdir(parents=True, exist_ok=True)
    with log.open("wb") as stream:
        subprocess.run(args, cwd=cwd, env=env, stdout=stream, stderr=subprocess.STDOUT, check=True)


def application(slot, desktop, binaries, web_root, plugins, previous_stamps):
    from orchestrate_build import atomic_json
    app = ordinary_path(slot / "app")
    assembly = app / "assembly.json"
    previous = read(assembly) or {"files": []}
    files = {name: path for name, path in files_at(binaries["Host"]).items()
             if name.startswith("runtimes/") or path.suffix in {".dll", ".json", ".exe"}}
    files["NexusPipeline.exe"] = files.pop("NexusPipeline.Host.exe")
    files.update(desktop)
    for prefix, root in (("desktop", binaries["Launcher"]), ("web", web_root), ("fast-plugins", plugins)):
        files.update((f"resources/{prefix}/{name}", path) for name, path in files_at(root).items()
                     if prefix != "desktop" or path.suffix != ".pdb")
    owned = {row["path"]: row for row in previous["files"]}
    unmanaged = files_at(app).keys() - owned.keys() - {"assembly.json"}
    if unmanaged:
        raise ValueError("Fast application contains unowned files: " + ", ".join(sorted(unmanaged)))
    sync_files(app, files, owned)
    rows, stamps = [], {}
    for name in sorted(files):
        path = app / name
        current = stamps[name] = stamp(path)
        prior = owned.get(name)
        rows.append(prior if prior and current == previous_stamps.get(name) and prior["sizeBytes"] == current[1]
                    else dict(path=name, sizeBytes=current[1], sha256=hash_file(path)))
    value = dict(format="nexus.fast.assembly", version=1, profile="fast", status="PASS_FAST_ASSEMBLED",
                 checks=SKIPPED, files=rows)
    if previous != value:
        atomic_json(assembly, value)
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
    from orchestrate_build import atomic_json
    with artifact_lock(slot):
        slot.mkdir(parents=True, exist_ok=True)
        owner_path = slot / "owner.json"
        owner = dict(format="nexus.fast.slot", version=1, host=str(host), plugins=str(partner))
        if (read(owner_path) or owner) != owner or (not owner_path.exists() and any(slot.iterdir())):
            raise ValueError("Fast slot has a different source owner")
        atomic_json(owner_path, owner)
        output.mkdir(parents=True, exist_ok=True)
        report = dict(format="nexus.build.summary", version=1, mode="fast", slot=str(slot),
                      jobs=args.jobs, checks=SKIPPED, timings={}, nodes={})
        phase = "startup"
        stage_start = started

        def advance(next_phase):
            nonlocal phase, stage_start
            now = monotonic()
            report["timings"][phase] = now - stage_start
            phase, stage_start = next_phase, now

        def save(status):
            report.update(status=status, wallSeconds=monotonic() - started)
            for path in {output, slot}:
                atomic_json(path / "summary.json", report)

        try:
            state_path = slot / "inputs.json"
            state = read(state_path) or {}
            env = dict(os.environ, DOTNET_ADD_GLOBAL_TOOLS_TO_PATH="false")
            env.setdefault("NUGET_PACKAGES", str(slot / "cache/nuget"))
            sdk = resolve_sdk(host, env, metadata_only=True)
            env = sdk_environment(env, sdk)
            node = shutil.which("node")
            if not node:
                raise ValueError("Node is required for fast asset builds")
            advance("hostWeb")
            web_root, state["web"], status = fast_web(host, slot / "web", env, node, state.get("web", {}), force=args.force)
            report["nodes"][phase] = dict(status=status)
            atomic_json(state_path, state)
            advance("hostCSharp")
            binaries, state["managed"], builds = managed(host, slot / "dotnet", env, sdk, args.jobs,
                                                          state.get("managed", {}), force=args.force)
            report["nodes"][phase] = dict(status="BUILT" if builds else "REUSED", buildCount=len(builds), projects=builds)
            atomic_json(state_path, state)
            advance("plugins")
            plugin_work, plugin_payload = slot / "cache/plugins", slot / "plugins"
            extra = ["--maa-archive", str(args.maa_archive)] if args.maa_archive else []
            command([sys.executable, "-B", str(partner / "tooling/fast_build_plugins.py"), "--host", str(host),
                     "--output", str(plugin_work), "--payload", str(plugin_payload), "--node", node, "--dotnet", sdk["path"],
                     "--sdk", str(binaries["Host"] / "NexusPipeline.Extensibility.dll"), "--jobs", str(args.jobs), *extra],
                    partner, env, slot / "plugins.log")
            report["nodes"][phase] = read(plugin_work / "summary.json")
            advance("desktop")
            desktop = fast_desktop(host, slot, args.electron_archive, force=args.force)
            advance("assembly")
            app, rows, state["assembly"] = application(slot, desktop, binaries, web_root, plugin_payload, state.get("assembly", {}))
            atomic_json(state_path, state)
            node = report["nodes"][phase] = dict(status="PASS_FAST_ASSEMBLED", application=str(app), files=rows)
            if args.stage_deploy:
                candidate, inventory = deployment_candidate(slot, app, rows)
                node.update(candidateRoot=str(candidate), candidateFiles=inventory)
            advance(None)
            save("PASS")
        except (OSError, RuntimeError, ValueError, subprocess.SubprocessError) as error:
            report.update(failedPhase=phase, error=str(error))
            advance(None)
            save("FAIL")
            raise
        print(f"PASS fast {report['wallSeconds']:.2f}s  {output / 'summary.json'}", flush=True)
        return report


def main():
    from orchestrate_build import parse, run_build
    return int(run_build(parse(["--mode", "fast", *sys.argv[1:]]), signing_key=None)["status"] != "PASS")


if __name__ == "__main__":
    raise SystemExit(main())
