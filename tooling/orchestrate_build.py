"""Coordinate local, acceptance, and fixed-source release builds."""
import argparse
import ast
from base64 import b64decode
from concurrent.futures import ThreadPoolExecutor
import json
import os
from datetime import datetime, timezone
from pathlib import Path
import shutil
import subprocess
import sys
from threading import Lock
from time import monotonic, time_ns
from types import SimpleNamespace
from uuid import uuid4

from artifact_lock import artifact_lock
from binary_inputs import hash_file
from build_inputs import build_context
from ci_assets import desktop_archive
from ci_plan import difference, host_scope, plugins, source_identity
from dotnet_sdk import resolve_sdk
from release_check import producer
from product_publish import PROJECTS
from source_snapshot import digest, external_directory, ordinary_path, source_paths, tree_files, write_json


GOOD = {"BUILT", "REUSED"}
RELEASE_FIELDS = ("source_commit", "partner_commit", "key_id", "metadata_root", "artifact_root", "generation", "sequence", "published_at")


def identity(value):
    return digest(json.dumps(value, sort_keys=True, separators=(",", ":")).encode())


def atomic_json(path, value):
    temporary = path.with_name(path.name + ".pending")
    write_json(temporary, value)
    temporary.replace(path)


def document(path):
    return json.loads(ordinary_path(path).read_bytes())


def file_record(path):
    path = ordinary_path(path)
    return dict(path=str(path), sizeBytes=path.stat().st_size, sha256=hash_file(path))


def stamp(path, info=None):
    info = ordinary_path(path).stat() if info is None else info
    return dict(path=str(path), mtimeNs=info.st_mtime_ns, sizeBytes=info.st_size)


def local_source(root):
    files = [stamp(path, path.stat()) | {"path": name} for name, path in source_paths(root)]
    return dict(sourceMode="local-uncommitted", sourceCommit=None, sourceTree=None,
                inputIdentity=identity(files), fileCount=len(files))


def python(root, path, *arguments):
    return [sys.executable, "-B", str(root / path), *map(str, arguments)]


class BuildRun:
    def __init__(self, slot, output, mode, jobs, inputs, *, started):
        self.slot, self.output = slot, output
        self.run = output / "runs" / uuid4().hex[:12]
        self.run.mkdir(parents=True)
        self.state = slot / "node-state"
        self.state.mkdir(exist_ok=True)
        self.records = {}
        self.summary_lock = Lock()
        self.started = monotonic() if started is None else started
        self.info = dict(format="nexus.build.summary", version=1, mode=mode, jobs=jobs, inputs=inputs,
                         slot=str(slot), run=str(self.run))

    def step(self, name, inputs, dependencies, action, *, cache):
        start = monotonic()
        sources = {key: self.records[key].get("outputIdentity") for key in dependencies}
        signature = identity(dict(version=2, inputs=inputs, dependencies=sources))
        log = self.run / (name + ".log")
        receipt = self.state / (name + ".json")
        record = dict(inputIdentity=signature, dependencies=list(dependencies),
                      queueSeconds=start - self.started, log=str(log))
        blockers = [key for key in dependencies if self.records[key]["status"] not in GOOD]
        if blockers:
            record.update(status="BLOCKED", exitCode=None, blockedBy=blockers)
        else:
            try:
                if cache and receipt.exists():
                    prior = document(receipt)
                    if prior["inputIdentity"] == signature:
                        self.verify_cached(prior)
                        record.update(prior, status="REUSED", log=str(log), queueSeconds=start - self.started)
                        log.write_text("Cached artifacts verified.\n", encoding="utf-8")
                if "status" not in record:
                    result, paths = action(log)
                    stamps = evidence(paths, result.get("trees", []))
                    delivery = name in {"application", "release-candidate"}
                    files = [file_record(Path(item["path"])) for item in stamps] if delivery else stamps
                    proof = dict(version=2, inputIdentity=signature, result=result, files=files,
                                 outputIdentity=identity([result, files]), exitCode=0)
                    if delivery:
                        proof["stamps"] = stamps
                    if cache:
                        atomic_json(receipt, proof)
                    record.update(proof, status="BUILT")
            except Exception as error:
                with log.open("a", encoding="utf-8") as stream:
                    stream.write(str(error) + "\n")
                record.update(status="FAILED", exitCode=getattr(error, "returncode", 1), error=str(error))
        record["seconds"] = monotonic() - start
        with self.summary_lock:
            self.records[name] = record
            print(f"{name:20} {record['status']:7} {record['seconds']:8.2f}s {log}", flush=True)
            self.publish(final=False)
        return record.get("result")

    def verify_cached(self, prior):
        if (prior.get("version") != 2
                or prior["outputIdentity"] != identity([prior["result"], prior["files"]])):
            raise ValueError("Cached node evidence changed")
        if evidence((item["path"] for item in prior["files"]), prior["result"].get("trees", [])) != prior.get("stamps", prior["files"]):
            raise ValueError("Cached node evidence changed")

    def publish(self, *, final):
        longest = {}
        for name, record in self.records.items():
            before, path = max((longest[key] for key in record["dependencies"]), default=(0, []))
            longest[name] = (before + record["seconds"], [*path, name])
        seconds, path = max(longest.values(), default=(0, []))
        states = {state: sum(node["status"] == state for node in self.records.values())
                  for state in ("BUILT", "REUSED", "FAILED", "BLOCKED")}
        status = "RUNNING" if not final else "FAIL" if states["FAILED"] or states["BLOCKED"] else "PASS"
        summary = dict(self.info, status=status, counts=states, wallSeconds=monotonic() - self.started,
                       criticalPath=dict(seconds=seconds, nodes=path), nodes=self.records)
        atomic_json(self.run / "summary.json", summary)
        atomic_json(self.output / "summary.json", summary)
        if final:
            print(f"{status}  {summary['wallSeconds']:.2f}s  built={states['BUILT']} reused={states['REUSED']} "
                  f"failed={states['FAILED']} blocked={states['BLOCKED']}  {self.run / 'summary.json'}", flush=True)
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


def toolchain(host):
    environment = build_environment()
    node = stamp(Path(shutil.which("node") or "").resolve(strict=True))
    npm = Path(node["path"]).parent / "node_modules/npm/bin/npm-cli.js"
    if not npm.is_file():
        npm = Path(shutil.which("npm") or "").resolve(strict=True)
    command = [node["path"], str(npm), "--version"] if npm.suffix == ".js" else [str(npm), "--version"]
    npm_version = subprocess.check_output(command, cwd=host, env=environment, text=True).strip()
    relevant = {key: value for key, value in environment.items()
                if key.upper().startswith(("NPM_", "NODE_", "NEXUS_")) or
                key.upper() in {"CI", "TEMP", "TMP", "PROCESSOR_ARCHITECTURE"}}
    sdk = resolve_sdk(host, environment, metadata_only=True)
    return dict(context=build_context(host, "test", environment, sdk=sdk, msbuild_properties=(), metadata_only=True),
                node=node, npm=dict(file=stamp(npm), version=npm_version), environmentHash=identity(relevant))


def tree(root, paths):
    return dict(root=str(root), paths=sorted(paths))


def evidence(paths, trees):
    remaining = {Path(path) for path in paths}
    records = {}
    for item in trees:
        root = ordinary_path(item["root"])
        pending = set(item["paths"])
        for path, attributes in tree_files(root, excluded=()):
            name = path.relative_to(root).as_posix()
            if name not in pending or path not in remaining:
                raise ValueError("Node file membership changed: " + str(path))
            pending.remove(name)
            remaining.remove(path)
            records[path] = stamp(path, attributes)
        if pending:
            raise ValueError("Cached node file membership changed: " + str(root))
    for path in remaining:
        records[path] = stamp(path)
    return [records[path] for path in sorted(records)]


def version_commands(host, partner):
    return [python(host, "tooling/nexus.py", "check", "--scope", "versions"),
            python(partner, "tooling/version_guard.py")]


def static_commands(host, partner):
    return [python(host, "tooling/nexus.py", "check", "--scope", scope) for scope in ("source", "contracts")] + [
        python(partner, "tooling/source_checks.py"), python(partner, "tooling/check_shared_tooling.py"),
        python(host, "tooling/sync_shared_tooling.py", "--check", "--plugins-root", partner)]


def checks(log, cwd, commands):
    invoke(log, cwd, *commands, signing_key=None)
    return {"status": "PASS"}, []


def scopes(host, partner, mode):
    declarations = plugins(partner)
    if mode == "acceptance":
        return dict(projects=["NexusPipeline." + name for name in PROJECTS], extensions=sorted(declarations),
                    web=True, desktop=True)
    host_changes = difference(host, None, None, None, True)[0]
    plugin_changes = difference(partner, None, None, None, True)[0]
    scope = host_scope(host_changes, host)
    selection = set(declarations) if scope["extensions"] else set()
    for path in plugin_changes:
        matched = {name for name, value in declarations.items() if path.startswith(value["path"] + "/")}
        if matched:
            selection.update(matched)
        elif path.startswith("plugins/managed/frontend-ui/"):
            selection.update(name for name, value in declarations.items() if value["frontend"])
        elif path.startswith("adapter-runtime/"):
            selection.update(name for name, value in declarations.items() if value["specialized"])
        elif not path.startswith(("docs/", "tests/", "metadata/", "packages/")) and path != "catalog.json" and not path.endswith(".md"):
            selection.update(declarations)
    return dict(scope, extensions=sorted(selection), changedPaths=dict(host=host_changes, plugins=plugin_changes))


def host_compile(log, host, build, projects, expected, jobs):
    arguments = []
    for project in projects:
        arguments.extend(("--project", project))
    invoke(log, host, python(host, "tooling/nexus.py", "build", "--profile", "test", "--output", build, "--jobs", jobs, *arguments), signing_key=None)
    current = build / "build-receipt.json"
    value = document(current)
    original = build / "runs" / value["runId"] / "build-receipt.json"
    binary = Path(value["binaryManifest"]["path"])
    source = value["source"]
    if local_source(host) != expected:
        raise ValueError("Host source changed between planning and compilation")
    files = [current, original, binary, Path(source["sourceManifestPath"])]
    artifacts = document(binary)
    source_files = document(Path(source["sourceManifestPath"]))["files"]
    files.extend(build / "build/bin" / item["path"] for item in artifacts)
    files.extend(Path(source["exportRoot"]) / row["path"] for row in source_files)
    trees = [tree(build / "build/bin", (row["path"] for row in artifacts)),
             tree(source["exportRoot"], (row["path"] for row in source_files))]
    if value["web"] is not None:
        web = value["web"]
        files.extend(Path(web["output"]) / item["path"] for item in web["artifacts"])
        files.extend((build / "web-receipt.json", Path(web["originalReceipt"])))
        trees.append(tree(web["output"], (row["path"] for row in web["artifacts"])))
    return dict(receipt=str(original), source=source, trees=trees), files


def sdk_compile(log, host, partner, build, output, cache):
    invoke(log, host, python(host, "tooling/nexus.py", "sdk-packages", "--build-root", build,
                            "--consumer-root", partner / "tests/consumers", "--output", output, "--cache", cache, "--compile-only"), signing_key=None)
    current = output / "sdk-consumers-current.json"
    result = document(current)
    return dict(receipt=result["receipt"]), [current, Path(result["receipt"]),
                                             *[Path(row["path"]) for row in result["packages"] + result["consumerArtifacts"]]]


def build_packages(log, partner, output, sdk, names, jobs, maa, expected):
    arguments = [arg for name in names for arg in ("--extension", name)]
    if maa is not None:
        arguments.extend(("--maa-archive", maa))
    invoke(log, partner, python(partner, "tooling/build_plugins_batch.py", "--sdk-receipt", sdk["receipt"],
                               "--output", output, "--jobs", jobs, *arguments), signing_key=None)
    batch = document(output / "batch-current.json")
    if batch.get("format") != "nexus.plugins.batch" or batch.get("version") != 1 or batch.get("status") != "PASS":
        raise ValueError("Plugin batch receipt did not qualify")
    if local_source(partner) != expected:
        raise ValueError("Plugins source changed between planning and the consumer snapshot")
    package_set = output / "package-set.json"
    entries, files = [], [Path(batch["receipt"]), package_set]
    for item in batch["packages"]:
        receipt, archive = Path(item["receipt"]), Path(item["artifact"])
        entries.append(dict(label=item["extensionId"] + "-package", receipt=str(receipt), sha256=hash_file(receipt)))
        files.extend((receipt, archive))
    if sorted(item["extensionId"] for item in batch["packages"]) != names:
        raise ValueError("Plugin batch did not cover the requested package set")
    write_json(package_set, dict(status="PASS", sdkReceiptSha256=batch["sdkReceiptSha256"], runs=entries))
    frontends = document(output / "frontend/build-receipt.json")["selectedExtensions"] if "frontend" in batch["nodes"] else []
    return dict(receipt=batch["receipt"], packageSet=str(package_set), packageCount=len(entries),
                frontends=sorted(frontends)), files


def publish_host(log, host, build, compile_result, output, archive, jobs):
    invoke(log, host, python(host, "tooling/nexus.py", "product-publish", "--profile", "test", "--acceptance",
                            "--build-root", build, "--build-receipt", compile_result["receipt"],
                            "--output", output, "--runtime-archive", archive, "--jobs", jobs), signing_key=None)
    current = output / "publish-current.json"
    receipt = Path(document(current)["receipt"])
    value = document(receipt)
    files = [current, receipt, Path(value["applicationManifest"]["path"]), output / "desktop/desktop-bundle.json"]
    files.extend(output / "desktop" / row["path"] for row in document(files[-1])["files"])
    files.extend(output / "publish" / project.lower() / row["path"]
                 for project, rows in value["published"].items() for row in rows)
    files.extend(Path(value[key]["path"]) for key in ("installerWorker", "uninstallerEntry"))
    return dict(receipt=str(receipt)), files


def fixture_key(host):
    source = (host / "tests/fixtures/StorageSeed/UpdateSourceSeed.cs").read_text(encoding="utf-8")
    literal = source.split("const string FixtureKey = ", 1)[1].split(";", 1)[0].strip()
    encoded = ast.literal_eval(literal)
    return b64decode(encoded, validate=True)


def next_sequence(root):
    ledger = root / "store-sequence.json"
    last = document(ledger)["sequence"] if ledger.exists() else 0
    sequence = max(last + 1, time_ns() // 1_000_000)
    atomic_json(ledger, dict(version=1, sequence=sequence))
    return sequence


def sign_store(log, host, root, package_set, channel, sequence, producer_sha256, packages):
    from release_catalog import create_catalog
    output = root / channel
    root.mkdir(parents=True, exist_ok=True)
    package_set = Path(package_set)
    if channel == "stable":
        selected = document(package_set)
        packages = [item for item in packages if item[0]["bundledByDefault"]]
        labels = {item[0]["extensionId"] + "-package" for item in packages}
        selected["runs"] = [item for item in selected["runs"] if item["label"] in labels]
        package_set = root / "first-install-packages.json"
        write_json(package_set, selected)
    key = root / (channel + "-fixture.der")
    with key.open("xb") as stream:
        stream.write(fixture_key(host))
    try:
        result = create_catalog(SimpleNamespace(package_set=package_set, output=output, key=key,
            node=Path(shutil.which("node")), key_id="fixture-only", generation=str(uuid4()), sequence=sequence,
            published_at=datetime.now(timezone.utc).isoformat(timespec="seconds").replace("+00:00", "Z"),
            metadata_root="https://store.example.test/metadata/store/1/",
            artifact_root="https://assets.example.test/releases/download/", profile="test", channel=channel,
            distribution_catalog=None, frozen_packages=packages, producer_sha256=producer_sha256))
    finally:
        key.unlink()
    log.write_text(result["status"] + "\n", encoding="utf-8")
    receipt = Path(result["receipt"])
    return result, [receipt, package_set, *Path(result["bundle"]).iterdir()]


def assemble(log, host, candidate, publication, plugins_result, sdk, stable, develop):
    from product_assembly import copy_file
    app = candidate / "release-payload"
    invoke(log, host, python(host, "tooling/nexus.py", "product-assemble", "--publication-root", publication,
                            "--output", app, "--bundle-root", Path(stable["receipt"]).parent), signing_key=None)
    receipt = app / "assembly.json"
    record = document(receipt)
    if record["status"] != "PASS_APPLICATION_ASSEMBLED" or not record["acceptance"]:
        raise ValueError("Complete acceptance application is missing")
    packages = document(Path(plugins_result["packageSet"]))["runs"]
    if len(packages) != 14 or len(plugins_result["frontends"]) != 5:
        raise ValueError("Acceptance requires 14 plugins and 5 frontend modules")
    paths = [receipt, *[app / row["path"] for row in record["files"] + record["initialExtensions"]["files"]]]
    stores = {}
    for channel, store in (("stable", stable), ("develop", develop)):
        bundle = candidate / "stores" / channel
        bundle.mkdir(parents=True)
        for row in document(Path(store["receipt"]))["files"]:
            target = bundle / row["path"]
            copy_file(Path(store["bundle"]) / row["path"], target, row, immutable_slot=candidate.parents[1])
            paths.append(target)
        stores[channel] = dict(bundle=str(bundle))
    catalog = document(candidate / "stores/develop/catalog.json")
    identities = {row["extensionId"]: [row["packageVersion"], row["artifact"]["sha256"], row["manifestSha256"]]
                  for row in catalog["entries"]}
    if len(catalog["entries"]) != 14 or len(identities) != 14:
        raise ValueError("Develop store must contain the 14 candidate package identities")
    wrapper = candidate / "plugins.json"
    write_json(wrapper, dict(store=stores["develop"], initialStore=stores["stable"], sdk=sdk["receipt"],
                             packageCount=len(packages), packages=packages))
    paths.append(wrapper)
    return dict(status=record["status"], receipt=str(receipt), candidateRoot=str(candidate), packageCount=len(packages),
                packageIdentities=identities, frontendCount=len(plugins_result["frontends"]),
                trees=[tree(candidate, (path.relative_to(candidate).as_posix() for path in paths))]), paths


def sign_acceptance_stores(run, host, slot_root, packaged, inputs):
    from release_catalog import package_inputs
    channels = ("develop", "stable")
    reservations = {channel: next_sequence(slot_root) for channel in channels}
    freeze = Lock()
    packages = None

    def store(channel):
        def sign(log):
            nonlocal packages
            with freeze:
                if packages is None:
                    packages = package_inputs(Path(packaged["packageSet"]))
            manifest = run.records["host-compile"]["result"]["source"]["sourceManifestPath"]
            producer = digest(json.dumps(document(manifest)["files"], sort_keys=True).encode())
            sequence = reservations[channel]
            return sign_store(log, host, run.slot / "stores" / str(sequence), packaged["packageSet"], channel,
                              sequence, producer, packages)
        return run.step("store-" + channel, inputs["host"], ["plugins-batch"], sign, cache=True)

    with ThreadPoolExecutor(max_workers=min(run.info["jobs"], len(channels))) as pool:
        list(pool.map(store, channels))


def build_local(args, run, host, partner, slot_root, versions, inputs):
    slot, scope = run.slot, scopes(host, partner, args.mode)
    run.info["scope"] = scope
    build = slot / "host"
    publication = slot / "publication"
    projects = scope["projects"]
    names = scope["extensions"]
    if names:
        projects = sorted(set(projects) | {"NexusPipeline.Extensibility"})
    prerequisites = tuple(versions)
    if projects:
        compiled = run.step("host-compile", [inputs["host"], projects, inputs["toolchain"]], prerequisites,
                            lambda log: host_compile(log, host, build, projects, inputs["host"], args.jobs), cache=True)

    def plugin_branch():
        sdk = run.step("sdk-compile-only", [inputs["plugins"], inputs["toolchain"]], ["host-compile"],
                       lambda log: sdk_compile(log, host, partner, build, slot / "sdk", slot_root / "cache"), cache=True)
        packaged = run.step("plugins-batch", [inputs["plugins"], inputs["maa"], names, inputs["toolchain"]], ["sdk-compile-only"],
                            lambda log: build_packages(log, partner, slot / "plugins", sdk, names, args.jobs,
                                                       args.maa_archive, inputs["plugins"]), cache=True)
        if args.mode == "acceptance":
            sign_acceptance_stores(run, host, slot_root, packaged, inputs)
        return sdk, packaged
    if scope["web"] and "NexusPipeline.Host" not in projects:
        def web(log):
            output = slot / "standalone-web"
            invoke(log, host, python(host, "tooling/web_build.py", "--output", output), signing_key=None)
            path = output / "web-receipt.json"
            receipt = document(path)
            return dict(receipt=str(path)), [path, *[Path(receipt["output"]) / row["path"] for row in receipt["artifacts"]]]
        run.step("host-web", [inputs["host"], inputs["toolchain"]], prerequisites, web, cache=True)
    if scope["desktop"]:
        def electron(log):
            path = args.electron_archive or desktop_archive(host, slot_root / "downloads")
            log.write_text(str(path) + "\n", encoding="utf-8")
            return dict(path=str(path)), [path]
        archive = run.step("electron-input", inputs["electron"], prerequisites, electron, cache=False)
    if args.mode == "acceptance":
        def product_branch():
            run.step("product-publish", [inputs["host"], inputs["toolchain"]], ["host-compile", "electron-input"],
                     lambda log: publish_host(log, host, build, compiled, publication, Path(archive["path"]), args.jobs), cache=True)

        if args.jobs >= 2:
            with ThreadPoolExecutor(max_workers=2) as pool:
                publication_task = pool.submit(product_branch)
                sdk, packaged = plugin_branch()
                publication_task.result()
        else:
            product_branch()
            sdk, packaged = plugin_branch()
        stable = run.records["store-stable"].get("result")
        develop = run.records["store-develop"].get("result")
        candidate = slot / "candidates" / run.run.name
        result = run.step("application", inputs["host"], ["product-publish", "plugins-batch", "store-stable", "store-develop"],
                          lambda log: assemble(log, host, candidate, publication, packaged, sdk, stable, develop), cache=True)
        if result:
            atomic_json(slot / "application-current.json", dict(candidateRoot=result["candidateRoot"],
                        outputIdentity=run.records["application"]["outputIdentity"]))
        return
    if names:
        plugin_branch()
    if scope["desktop"]:
        def desktop(log):
            output = slot / "desktop"
            invoke(log, host, python(host, "tooling/nexus.py", "desktop-bundle", "--output", output,
                                    "--runtime-archive", archive["path"]), signing_key=None)
            path = output / "desktop-bundle.json"
            return dict(receipt=str(path)), [path, *[output / row["path"] for row in document(path)["files"]]]
        run.step("desktop", inputs["host"], ["electron-input"], desktop, cache=True)


def run_build(args, *, signing_key):
    started = monotonic()
    if args.mode == "release":
        require_release_workflow()
    host, partner = (ordinary_path(path).resolve(strict=True) for path in (args.host_root, args.plugins_root))
    slot_root, output = (external_directory(partner, external_directory(host, path))
                         for path in (args.slot_root, args.output))
    if args.mode == "fast":
        from fast_build import run_fast
        return run_fast(args, host, partner, slot_root, output, started=started)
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
        release = args.mode == "release"
        source = (lambda root: source_identity(root, commit=None)) if release else local_source
        record = file_record if release else stamp
        inputs = dict(host=source(host), plugins=source(partner),
                      electron=record(args.electron_archive or host / "apps/desktop/runtime-lock.json"),
                      maa=record(args.maa_archive or partner / "plugins/managed/maa-framework/runtime.release.json"),
                      toolchain=toolchain(host))
        run = BuildRun(slot, output, args.mode, args.jobs, inputs, started=started)
        versions = ["versions"]
        run.step("versions", [inputs["host"], inputs["plugins"]], [],
                 lambda log: checks(log, host, version_commands(host, partner)), cache=False)
        if args.check or args.mode == "acceptance":
            run.step("static-checks", [inputs["host"], inputs["plugins"]], ["versions"],
                     lambda log: checks(log, host, static_commands(host, partner)), cache=False)
            versions.append("static-checks")
        if args.mode == "release":
            def release(log):
                context = {name: getattr(args, name) for name in RELEASE_FIELDS}
                candidate = slot / "official" / uuid4().hex[:12]
                invoke(log, host, python(host, "tooling/release_build.py", "--source-root", host, "--partner-root", partner,
                    "--output", candidate, "--jobs", args.jobs,
                    *[arg for name, value in context.items() for arg in ("--" + name.replace("_", "-"), value)],
                    *[arg for name, value in (("--electron-archive", args.electron_archive), ("--maa-archive", args.maa_archive))
                      if value is not None for arg in (name, value)]), signing_key=signing_key)
                return document(candidate / "build.json"), [candidate / "build.json"]
            run.step("release-candidate", [inputs, args.source_commit, args.partner_commit], versions, release, cache=False)
        else:
            build_local(args, run, host, partner, slot_root, versions, inputs)
        return run.publish(final=True)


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
