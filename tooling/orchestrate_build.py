"""Coordinate the local build modes and delegate official candidate creation."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import sys
from time import monotonic
from uuid import uuid4

from artifact_lock import artifact_lock
from source_snapshot import hash_file
from ci_check import desktop_archive
from ci_check import local_scope
from release_build import producer
from source_snapshot import external_directory, ordinary_path, write_json

RELEASE_FIELDS = ("source_commit", "partner_commit", "key_id", "metadata_root", "artifact_root", "generation", "sequence", "published_at")


def atomic_json(path, value):
    temporary = path.with_suffix(".pending")
    write_json(temporary, value)
    temporary.replace(path)


def document(path):
    return json.loads(ordinary_path(path).read_bytes())


def file_record(path):
    path = ordinary_path(path)
    return dict(path=str(path), sizeBytes=path.stat().st_size, sha256=hash_file(path))


def python(root, path, *arguments):
    return [sys.executable, "-B", str(root / path), *map(str, arguments)]


class BuildRun:
    def __init__(self, slot, output, mode, jobs, started):
        self.slot, self.output, self.started = slot, output, started
        self.run = output / "runs" / uuid4().hex[:12]
        self.run.mkdir(parents=True)
        self.nodes = {}
        self.info = dict(format="nexus.build.summary", version=1, mode=mode, jobs=jobs,
                         slot=str(slot), run=str(self.run), nodes=self.nodes)

    def step(self, name, action, dependencies=()):
        started = monotonic()
        log = self.run / (name + ".log")
        node = self.nodes[name] = dict(log=str(log), dependencies=list(dependencies))
        blockers = [key for key in dependencies if self.nodes[key]["status"] != "BUILT"]
        result = None
        if blockers:
            node.update(status="BLOCKED", blockedBy=blockers, exitCode=None)
        else:
            try:
                result = action(log)
                node.update(status="BUILT", result=result, exitCode=0)
            except (OSError, KeyError, ValueError, subprocess.SubprocessError) as error:
                with log.open("a", encoding="utf-8") as stream:
                    stream.write(str(error) + "\n")
                node.update(status="FAILED", error=str(error), exitCode=getattr(error, "returncode", 1))
        node["seconds"] = monotonic() - started
        print(f"{name:20} {node['status']:7} {node['seconds']:8.2f}s {log}", flush=True)
        return result

    def publish(self):
        counts = {state: sum(node["status"] == state for node in self.nodes.values())
                  for state in ("BUILT", "REUSED", "FAILED", "BLOCKED")}
        status = "FAIL" if counts["FAILED"] or counts["BLOCKED"] else "PASS"
        summary = dict(self.info, status=status, counts=counts, wallSeconds=monotonic() - self.started)
        for path in (self.run, self.output):
            atomic_json(path / "summary.json", summary)
        return summary


def build_environment():
    return {key: value for key, value in os.environ.items() if not key.upper().startswith("NEXUS_SIGNING_")}


def invoke(log, cwd, *commands, signing_key):
    environment = build_environment()
    if signing_key is not None:
        producer("host")
        environment["NEXUS_SIGNING_KEY"] = signing_key
    with log.open("wb") as stream:
        for command in commands:
            subprocess.run(command, cwd=cwd, env=environment, stdout=stream, stderr=subprocess.STDOUT, check=True)


def build_local(args, run, host, partner, slot_root, prerequisites):
    slot = run.slot
    scope = run.info["scope"] = local_scope(host, partner, args.mode)
    build, publication = slot / "host", slot / "publication"
    projects, names = set(scope["projects"]), scope["extensions"]
    if names:
        projects.add("NexusPipeline.Extensibility")

    def command(name, repo, script, *argv, dependencies=(), read=None):
        def action(log):
            invoke(log, repo, python(repo, script, *argv), signing_key=None)
            return read() if read else None
        return run.step(name, action, dependencies)

    def nexus(name, *argv, **kwargs):
        return command(name, host, "tooling/nexus.py", *argv, **kwargs)

    if projects:
        compiled = nexus("host-compile", "build", "--profile", "test", "--output", build, "--jobs", args.jobs,
                         *[arg for name in sorted(projects) for arg in ("--project", name)], dependencies=prerequisites,
                         read=lambda: document(build / "build-receipt.json"))
    if scope["web"] and "NexusPipeline.Host" not in projects:
        command("host-web", host, "tooling/web_build.py", "--output", slot / "standalone-web", dependencies=prerequisites)
    if names:
        sdk = nexus("sdk-compile-only", "sdk-packages", "--build-root", build, "--output", slot / "sdk",
                    "--consumer-root", partner / "tests/consumers", "--cache", slot_root / "cache", "--compile-only",
                    dependencies=("host-compile",), read=lambda: document(slot / "sdk/sdk-consumers-current.json"))
        arguments = [arg for name in names for arg in ("--extension", name)]
        if args.maa_archive:
            arguments.extend(("--maa-archive", args.maa_archive))
        batch = command("plugins-batch", partner, "tooling/build_plugins_batch.py", "--output", slot / "plugins",
                        "--sdk-receipt", sdk and sdk["receipt"], "--jobs", args.jobs, *arguments,
                        dependencies=("sdk-compile-only",), read=lambda: document(slot / "plugins/batch-current.json"))
    if scope["desktop"]:
        archive = run.step("electron-input", lambda log: args.electron_archive or desktop_archive(host, slot_root / "downloads"),
                           prerequisites)
        if archive:
            run.nodes["electron-input"]["result"] = str(archive)
        if args.mode == "dev":
            nexus("desktop", "desktop-bundle", "--output", slot / "desktop", "--runtime-archive", archive,
                  dependencies=("electron-input",))
    if args.mode == "acceptance":
        from product_assembly import finish_acceptance
        original = build / "runs" / (compiled["runId"] if compiled else "blocked") / "build-receipt.json"
        nexus("product-publish", "product-publish", "--profile", "test", "--acceptance", "--build-root", build,
              "--build-receipt", original, "--output", publication, "--runtime-archive", archive, "--jobs", args.jobs,
              dependencies=("host-compile", "electron-input"))
        run.step("application", lambda log: finish_acceptance(log, run, host, slot_root, publication, compiled, sdk, batch),
                 ("product-publish", "plugins-batch"))


def run_build(args, *, signing_key):
    started = monotonic()
    host, partner = (ordinary_path(path).resolve(strict=True) for path in (args.host_root, args.plugins_root))
    slot_root, output = (external_directory(partner, external_directory(host, path))
                         for path in (args.slot_root, args.output))
    if args.mode == "fast":
        from fast_build import run_fast
        return run_fast(args, host, partner, slot_root, output, started=started)
    if args.mode == "release":
        require_release_workflow()
    with artifact_lock(slot_root):
        slot_root.mkdir(parents=True, exist_ok=True)
        active = slot_root / (args.mode + "-active.json")
        if args.force or not active.exists():
            slot = slot_root / args.mode / uuid4().hex[:12]
            slot.mkdir(parents=True)
            atomic_json(active, dict(version=1, slot=str(slot)))
        else:
            slot = ordinary_path(document(active)["slot"]).resolve(strict=True)
            if slot.parent != slot_root / args.mode:
                raise ValueError("Build slot is outside its mode workspace")
        run = BuildRun(slot, output, args.mode, args.jobs, started)
        run.step("versions", lambda log: invoke(log, host, python(host, "tooling/nexus.py", "check", "--scope", "versions"),
                                               python(partner, "tooling/version_guard.py"), signing_key=None))
        prerequisites = ["versions"]
        if args.check or args.mode == "acceptance":
            commands = [python(host, "tooling/nexus.py", "check", "--scope", name) for name in ("source", "contracts")]
            commands += [python(partner, "tooling/" + name + ".py") for name in ("source_checks", "check_shared_tooling")]
            commands.append(python(host, "tooling/sync_shared_tooling.py", "--check", "--plugins-root", partner))
            run.step("static-checks", lambda log: invoke(log, host, *commands, signing_key=None), prerequisites)
            prerequisites = ["static-checks"]
        if args.mode == "release":
            candidate = slot / "official" / uuid4().hex[:12]
            options = [arg for name in (*RELEASE_FIELDS, "electron_archive", "maa_archive")
                       if (value := getattr(args, name)) is not None for arg in ("--" + name.replace("_", "-"), value)]
            def release(log):
                invoke(log, host, python(host, "tooling/release_build.py", "--source-root", host, "--partner-root",
                                        partner, "--output", candidate, "--jobs", args.jobs, *options), signing_key=signing_key)
                return document(candidate / "build.json")
            run.step("release-candidate", release, prerequisites)
        else:
            build_local(args, run, host, partner, slot_root, prerequisites)
        return run.publish()


def require_release_workflow():
    try:
        producer("host")
    except ValueError as error:
        raise ValueError("Production candidates require the official workflow_dispatch on protected main") from error


def parse(argv):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--host-root", type=Path, default=Path(__file__).resolve().parent.parent)
    parser.add_argument("--plugins-root", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--slot-root", type=Path, required=True)
    parser.add_argument("--mode", choices=("dev", "fast", "acceptance", "release"), default="dev")
    parser.add_argument("--jobs", type=int, default=min(os.cpu_count() or 2, 4))
    parser.add_argument("--check", action="store_true")
    parser.add_argument("--force", action="store_true")
    parser.add_argument("--stage-deploy", action="store_true")
    parser.add_argument("--electron-archive", type=Path)
    parser.add_argument("--maa-archive", type=Path)
    for name in RELEASE_FIELDS:
        parser.add_argument("--" + name.replace("_", "-"))
    args = parser.parse_args(argv)
    if args.jobs < 1:
        parser.error("--jobs must be positive")
    if args.stage_deploy and args.mode != "fast":
        parser.error("--stage-deploy requires --mode fast")
    if args.mode == "release":
        require_release_workflow()
        if any(not getattr(args, name) for name in RELEASE_FIELDS):
            parser.error("release requires both fixed commits and the complete signing context")
    args.plugins_root = args.plugins_root or args.host_root.parent / "NexusPipeline-Plugins"
    return args


def main():
    os.environ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false"
    try:
        args = parse(argv=None)
        signing_key = os.environ.get("NEXUS_SIGNING_KEY") if args.mode == "release" else None
        for key in os.environ.keys() - build_environment().keys():
            del os.environ[key]
        return int(run_build(args, signing_key=signing_key)["status"] != "PASS")
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        print(f"ERROR: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
