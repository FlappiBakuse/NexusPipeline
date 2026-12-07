"""Build the same Web assets for the Host and Electron in an owned external slot."""
import argparse
import json
import os
import shutil
import subprocess
import sys
import time
import uuid
from build_inputs import web_inputs
from build_product import build_environment, update_export
from datetime import datetime, timezone
from pathlib import Path
from source_snapshot import digest, external_directory, write_json


def verify_lock(root):
    project = root / "apps/web"
    package = json.loads((project / "package.json").read_bytes())
    lock = json.loads((project / "package-lock.json").read_bytes())
    if lock.get("lockfileVersion") != 3 or lock.get("name") != package["name"] or lock.get("version") != package["version"]:
        raise ValueError("Web native dependency lock identity differs")
    for group in ("dependencies", "devDependencies"):
        if lock["packages"][""][group] != package[group]:
            raise ValueError("Web dependency pins differ from their native lock")


def build_web(root, output, update_lock, source, prepare_only):
    output = external_directory(root, output)
    source = source or update_export(root, output, captured=None)
    frozen = Path(source["exportRoot"])
    work = output / "web-workspace"
    run = output / "web-runs" / (datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%S") + "-" + uuid.uuid4().hex[:8])
    run.mkdir(parents=True)
    env = build_environment(output)
    component = web_inputs(frozen, env, verified_files=None)
    reusable = None if update_lock or prepare_only else reuse_web(output, component)
    if reusable is not None:
        receipt = {**reusable, "source": source, "commands": [], "reused": True, "preparation": "NOT_RUN",
                   "scope": "Browser assets reused after current component and artifact verification"}
        write_json(run / "receipt.json", receipt)
        write_json(output / "web-receipt.json", receipt)
        return 0
    ownership = work / "owned-source.json"
    previous = json.loads(ownership.read_bytes()) if ownership.exists() else []
    names = []
    for name in ('startup-content.css', 'nexuspipeline.ico'):
        relative = 'apps/desktop/' + name
        names.append(relative)
        target = work / relative
        if target.is_symlink() or target.is_junction():
            raise ValueError("Linked Web build source")
        target.parent.mkdir(parents=True, exist_ok=True)
        data = (frozen / relative).read_bytes()
        if not target.exists() or target.read_bytes() != data:
            target.write_bytes(data)
    for prefix in ("apps/web", "sdk/frontend/src"):
        for path in sorted((frozen / prefix).rglob("*")):
            if not path.is_file():
                continue
            name = path.relative_to(frozen).as_posix()
            names.append(name)
            target = work / name
            if target.is_symlink() or target.is_junction():
                raise ValueError("Linked Web build source")
            target.parent.mkdir(parents=True, exist_ok=True)
            if not target.exists() or target.read_bytes() != path.read_bytes():
                target.write_bytes(path.read_bytes())
    for name in set(previous) - set(names):
        path = (work / name).resolve()
        if work not in path.parents:
            raise ValueError("Web source removal outside owned slot")
        path.unlink()
    write_json(ownership, names)
    project = work / "apps/web"
    env.setdefault("npm_config_cache", str(output.parent / "cache/npm"))
    npm = shutil.which("npm.cmd" if os.name == "nt" else "npm")
    if not npm:
        raise ValueError("npm is required to build Web source")
    lock = project / "package-lock.json"
    commands = []
    if update_lock:
        commands.append(("preparation", [npm, "install", "--package-lock-only", "--ignore-scripts", "--no-audit", "--no-fund"]))
    else:
        if not lock.is_file():
            raise ValueError("Resolve the pinned Web lock with --update-lock first")
        marker = project / "node_modules/.nexus-lock"
        if not marker.exists() or marker.read_text() != digest(lock.read_bytes()):
            commands.append(("preparation", [npm, "ci", "--ignore-scripts", "--no-audit", "--no-fund"]))
        node = shutil.which("node")
        if not prepare_only:
            commands.extend([
                ("lint", [node, str(frozen / "tooling/frontend_syntax.mjs"), "--root", str(frozen), "--modules", str(project / "node_modules")]),
                ("lint", [node, str(frozen / "tooling/frontend_theme.mjs"), "--root", str(frozen)]),
                ("lint", [node, str(frozen / "tooling/frontend_boundaries.mjs"), "--root", str(frozen), "--modules", str(project / "node_modules"), "--output", str(run / 'boundaries.json')]),
                ("typecheck", [node, str(project / "node_modules/vue-tsc/bin/vue-tsc.js"), "--noEmit"]),
                ("build", [node, str(project / "node_modules/vite/bin/vite.js"), "build"])])
    results = []
    stages = dict.fromkeys(("preparation", "lint", "typecheck", "build"), "NOT_RUN")
    code = 0
    for index, (responsibility, command) in enumerate(commands):
        started = time.monotonic()
        log_path = run / f"{index}.log"
        print("web: " + " ".join(command), flush=True)
        with log_path.open("w", encoding="utf-8", newline="\n") as log:
            process = subprocess.Popen(command, cwd=project, env=env, stdout=subprocess.PIPE,
                                       stderr=subprocess.STDOUT, encoding="utf-8", errors="replace")
            for line in process.stdout:
                print(line, end="", flush=True)
                log.write(line)
            code = process.wait()
        results.append({"responsibility": responsibility, "command": command, "exitCode": code, "elapsedSeconds": time.monotonic() - started, "log": str(log_path)})
        stages[responsibility] = "FAIL" if code else "PASS"
        if code:
            break
        if len(command) > 1 and command[1] == "ci":
            (project / "node_modules/.nexus-lock").write_text(digest(lock.read_bytes()), encoding="utf-8")
    if not code and update_lock:
        if (root / "apps/web/package.json").read_bytes() != (project / "package.json").read_bytes():
            raise ValueError("Web pins changed during lock resolution")
        (root / "apps/web/package-lock.json").write_bytes(lock.read_bytes().replace(b"\r\n", b"\n"))
    receipt = {"status": "PASS" if code == 0 else "FAIL", "source": source, "commands": results,
               "preparation": stages.pop("preparation"),
               "responsibilities": {**stages, "test": "NOT_RUN"},
               "componentInputs": component, "reused": False,
               "output": str(project if prepare_only else project / "dist"),
               "scope": "dependency-preparation-only" if prepare_only else "lock-resolution" if update_lock else "Web typecheck and production assets"}
    if code == 0 and not update_lock and not prepare_only:
        receipt["artifacts"] = artifact_records(project / "dist")
        original = run / "compiled.json"
        write_json(original, receipt)
        receipt.update(originalReceipt=str(original), originalReceiptSha256=digest(original.read_bytes()))
    write_json(run / "receipt.json", receipt)
    write_json(output / ("web-preparation.json" if prepare_only else "web-receipt.json"), receipt)
    return code


def artifact_records(directory):
    directory = Path(directory)
    records = []
    for path in sorted(directory.rglob("*")):
        if path.is_symlink() or path.is_junction():
            raise ValueError("Browser artifact cannot be a link")
        if path.is_file():
            data = path.read_bytes()
            records.append({"path": path.relative_to(directory).as_posix(), "sizeBytes": len(data), "sha256": digest(data)})
    if not records:
        raise ValueError("Reusable browser assets are missing")
    return records


def reuse_web(output, component):
    latest = output / "web-receipt.json"
    if not latest.is_file():
        return None
    previous = json.loads(latest.read_bytes())
    if previous.get("status") != "PASS" or previous.get("componentInputs") != component or not previous.get("artifacts"):
        return None
    original = Path(previous.get("originalReceipt", ""))
    if not original.is_file() or digest(original.read_bytes()) != previous.get("originalReceiptSha256"):
        raise ValueError("Original browser build evidence changed")
    compiled = json.loads(original.read_bytes())
    if any(previous.get(key) != compiled.get(key) for key in ("status", "componentInputs", "artifacts", "output", "responsibilities")):
        raise ValueError("Browser reuse metadata differs from its original compiler evidence")
    if artifact_records(previous["output"]) != previous["artifacts"]:
        raise ValueError("Reusable browser artifact set or bytes changed")
    return previous


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path)
    parser.add_argument("--update-lock", action="store_true")
    parser.add_argument("--check-lock", action="store_true")
    parser.add_argument("--prepare-only", action="store_true", help="Sync owned Web source and locked dependencies without compiling product assets")
    args = parser.parse_args()
    if args.check_lock:
        verify_lock(Path(__file__).resolve().parent.parent)
        raise SystemExit(0)
    if args.output is None:
        parser.error("--output is required for Web builds")
    if args.prepare_only and args.update_lock:
        parser.error("--prepare-only cannot update the dependency lock")
    raise SystemExit(build_web(Path(__file__).resolve().parent.parent, args.output, args.update_lock, prepare_only=args.prepare_only, source=None))
