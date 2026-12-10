"""Fixed-scope PR compilation and packaging; no tests or publication."""
import argparse
import json
import os
from pathlib import Path
import sys
import hashlib
import urllib.request
from datetime import datetime, timezone
import subprocess
import time
import re
from git_source import clean_commit, git, git_identity
from source_snapshot import ALGORITHM, source_files, write_json


sys.dont_write_bytecode = True


KIND = "host"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    plan = commands.add_parser("plan")
    for name in ("base", "head", "checkout"):
        plan.add_argument("--" + name)
    plan.add_argument("--local", action="store_true", help="Offline uncommitted scope preview; cannot run as a PR check")
    plan.add_argument("--partner-root", type=Path)
    plan.add_argument("--report", type=Path, required=True)
    run = commands.add_parser("run")
    run.add_argument("--plan", type=Path, required=True)
    run.add_argument("--partner-root", type=Path)
    run.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    root = Path(__file__).resolve().parent.parent
    partner = args.partner_root.resolve(strict=True) if args.partner_root else None
    try:
        if args.command == "plan":
            target = args.report.absolute()
            if target.exists() or any(p.is_symlink() or p.is_junction() for p in (target, *target.parents)):
                raise ValueError("CI plan output is occupied or crosses a link")
            target = target.resolve()
            if root == target or root in target.parents or partner and (partner == target or partner in target.parents):
                raise ValueError("CI plan must be outside both input repositories")
            result = make_plan(root, KIND, args.base, args.head, args.checkout, args.local, partner)
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
            if not args.local and os.environ.get("GITHUB_OUTPUT"):
                with Path(os.environ["GITHUB_OUTPUT"]).open("a", encoding="utf-8") as stream:
                    for name in ("partnerRequired", "nodeRequired", "dotnetRequired"):
                        stream.write(name + "=" + str(result[name]).lower() + "\n")
                    if result["partnerRequired"]:
                        stream.write("partnerSha=" + result["partner"]["commit"] + "\n")
            print(json.dumps({"status": "PLAN_PREPARED", "report": str(target), "scope": result["scope"],
                              "qualification": result["qualification"], "forbiddenChanges": len(result["forbiddenChanges"])}))
        else:
            result = run_check(root, KIND, json.loads(args.plan.read_bytes()), partner, args.output)
            print(json.dumps({"status": result["status"], "report": str(args.output / "report.json")}))
        return 0
    except (OSError, ValueError) as error:
        print("ERROR: " + str(error), file=sys.stderr)
        if "复验命令:" not in str(error):
            print(
                f"  原因: {error}\n"
                "  禁止绕过: 不得跳过失败门禁或手改计划和回执。\n"
                "  替代方案: 按错误修正检出、固定输入或仓外输出目录，重新生成 CI 计划。\n"
                f"  复验命令: {subprocess.list2cmdline(['python', '-B', *sys.argv])}",
                file=sys.stderr,
            )
        return 1


def download(url, target, digest, size):
    target.parent.mkdir(parents=True, exist_ok=True)
    if not target.exists():
        request = urllib.request.Request(url, headers={"User-Agent": "NexusPipeline-CI"})
        with urllib.request.urlopen(request, timeout=120) as response, target.open("xb") as stream:
            total = 0
            while block := response.read(1024 * 1024):
                total += len(block)
                if total > (size if size is not None else 1024 * 1024 * 1024):
                    raise ValueError("Pinned binary input exceeds its size bound")
                stream.write(block)
    with target.open("rb") as stream:
        actual = hashlib.file_digest(stream, "sha256").hexdigest()
    if actual != digest or size is not None and target.stat().st_size != size:
        raise ValueError("Pinned binary input digest or size differs")
    return target


def desktop_archive(host, output):
    pin = json.loads((host / "apps/desktop/runtime-lock.json").read_bytes())
    return download(pin["url"], output / "electron.zip", pin["sha256"], pin["sizeBytes"])


def external(root, partner, output):
    output = output.absolute()
    if any(path.is_symlink() or path.is_junction() for path in (output, *output.parents)):
        raise ValueError("CI output cannot cross a link")
    output = output.resolve()
    for source in (root, partner):
        if source and (source == output or source in output.parents or output in source.parents):
            raise ValueError("CI output must be disjoint from both input repositories")
    if output.exists() and any(output.iterdir()):
        raise ValueError("CI output must be new or empty")
    output.mkdir(parents=True, exist_ok=True)
    return output


def command_runner(output, environment, report, receipt):
    def run(label, command, cwd):
        started = time.monotonic()
        log = output / (label + ".log")
        with log.open("wb") as stream:
            result = subprocess.run(command, cwd=cwd, env=environment, stdout=stream, stderr=subprocess.STDOUT)
        report["commands"].append(dict(label=label, command=command, cwd=str(cwd), exitCode=result.returncode,
                                       seconds=time.monotonic()-started, log=str(log)))
        write_json(output / receipt, report)
        if result.returncode:
            replay = subprocess.list2cmdline(command)
            reason = f"{label} failed: {log}"
            raise ValueError(
                f"{reason}\n"
                f"  原因: 步骤 {label} 退出码为 {result.returncode}，详情见 {log}。\n"
                "  禁止绕过: 不得跳过失败门禁、修改 CI 计划缩减步骤或伪造回执。\n"
                "  替代方案: 按日志首个错误修复该域的源码或锁定输入，保留计划要求的验证范围。\n"
                f"  复验命令: 在 {cwd} 单独运行 {replay}"
            )

    def python(label, repository, script, *arguments):
        run(label, [sys.executable, "-B", str(repository / script), *map(str, arguments)], repository)

    return run, python


def run_check(root, kind, plan, partner, output):
    if kind != "host" or plan["kind"] != kind or plan["repository"] != REPOSITORIES[kind]:
        raise ValueError("PR plan belongs to a different repository")
    verify_plan(root, plan)
    output = external(root, partner, output)
    environment = os.environ.copy()
    temporary = output / "cache/tmp"
    temporary.mkdir(parents=True)
    environment.update(TEMP=str(temporary), TMP=str(temporary), PYTHONDONTWRITEBYTECODE="1")
    environment.setdefault("npm_config_cache", str(output / "cache/npm"))
    report = {"status": "IN_PROGRESS", "qualification": "pull-request-check-only", "publishable": False,
              "plan": plan, "commands": [], "startedAt": datetime.now(timezone.utc).isoformat()}

    _, python = command_runner(output, environment, report, "report.json")
    write_json(output / "report.json", report)
    try:
        scope = plan["scope"]
        if not (scope["projects"] or scope["extensions"]):
            python("source-check", root, "tooling/nexus.py", "check", "--scope", "source")
        if not plan["productionRequired"]:
            report.update(status="PASS", scope="Source check only; no product compiler or tests invoked")
            return report
        host = root
        consumer = None
        partner_before = None
        if plan["partnerRequired"]:
            other = "plugins"
            expected = plan["partner"]
            if partner is None or expected["repository"] != REPOSITORIES[other] or expected["ref"] != "refs/heads/next":
                raise ValueError("Fixed partner checkout is required")
            partner_before = source_identity(partner, full_sha(expected["commit"]))
            report["partnerSource"] = partner_before
            consumer = partner
        build = output / "host-build"
        projects = scope["projects"]
        if projects:
            arguments = ["build", "--profile", "production", "--output", build, "--git-commit", plan["checkout"]]
            for project in projects:
                arguments.extend(["--project", project])
            python("host-production", host, "tooling/nexus.py", *arguments)
        elif scope["web"]:
            python("web-production", host, "tooling/web_build.py", "--output", build)
        if scope["desktop"]:
            archive = desktop_archive(host, output / "binary-inputs")
            python("desktop-production", host, "tooling/nexus.py", "desktop-bundle", "--runtime-archive", archive,
                   "--output", output / "desktop")
        if scope["extensions"]:
            package_plugins(python, host, consumer, build, output, scope["extensions"], report,
                            git_commit=plan["partner"]["commit"], jobs=2, maa_archive=None, release=False)
        verify_plan(root, plan)
        if partner_before is not None and source_identity(partner, plan["partner"]["commit"]) != partner_before:
            raise ValueError("Partner source changed during its production check")
        report.update(status="PASS", scope="Selected production compilation, SDK consumers and package assembly; no project tests")
        return report
    except Exception as failure:
        report.update(status="FAIL", error=str(failure))
        raise
    finally:
        report["completedAt"] = datetime.now(timezone.utc).isoformat()
        write_json(output / "report.json", report)


def package_plugins(python, host, consumer, build, output, selected, report, *,
                    git_commit, jobs, maa_archive, release):
    python("sdk-packages", host, "tooling/nexus.py", "sdk-packages", "--build-root", build,
           "--consumer-root", consumer / "tests/consumers", "--output", output / "sdk", "--cache", output / "cache", "--compile-only")
    sdk = Path(json.loads((output / "sdk/sdk-consumers-current.json").read_bytes())["receipt"])
    arguments = ["--sdk-receipt", sdk, "--output", output / "plugin-batch", "--jobs", jobs]
    for option, value in (("--git-commit", git_commit), ("--maa-archive", maa_archive)):
        if value is not None:
            arguments.extend([option, value])
    if release:
        arguments.append("--release")
    for name in selected:
        arguments.extend(["--extension", name])
    if not selected:
        report.update(packages=[], sdkReceipt=str(sdk))
        return
    python("plugin-batch", consumer, "tooling/build_plugins_batch.py", *arguments)
    batch = json.loads((output / "plugin-batch/batch-current.json").read_bytes())
    if batch.get("format") != "nexus.plugins.batch" or batch.get("version") != 1 or batch.get("status") != "PASS":
        raise ValueError("Plugin batch receipt did not qualify")
    report.update(packages=batch["packages"], sdkReceipt=str(sdk), pluginBatch=batch["receipt"])


REPOSITORIES = {"host": "FlappiBakuse/NexusPipeline", "plugins": "FlappiBakuse/NexusPipeline-Plugins"}
DEFAULTS = ["@bundled"]


def source_identity(root, commit):
    return recorded_source_identity(root, commit, source_files(root, contents=None))


def recorded_source_identity(root, commit, records):
    manifest = (json.dumps({"manifestAlgorithm": ALGORITHM, "files": records},
                           ensure_ascii=False, indent=2) + "\n").encode("utf-8")
    identity = git_identity(root, commit, records) if commit else {
        "sourceMode": "local-uncommitted", "sourceCommit": None, "sourceTree": None}
    return {**identity, "sourceSnapshotHash": hashlib.sha256(manifest).hexdigest(), "fileCount": len(records)}


def full_sha(value):
    if not value or not re.fullmatch(r"[0-9a-f]{40}", value):
        raise ValueError("PR identities require full lowercase Git SHAs")
    return value


def difference(root, base, head, checkout, local):
    if local:
        changed = git(root, "diff", "--name-only", "--no-renames", "-z", "HEAD", data=None)
        changed += git(root, "ls-files", "--others", "--exclude-standard", "-z", data=None)
        return sorted(set(changed.decode("utf-8").split("\0")) - {""}), None
    for value in (base, head, checkout):
        full_sha(value)
    clean_commit(root, checkout)
    parents = git(root, "show", "-s", "--format=%P", checkout, data=None).decode().split()
    if checkout != head and (len(parents) != 2 or set(parents) != {base, head}):
        raise ValueError("Checkout is neither the PR head nor its exact base/head merge")
    merge = git(root, "merge-base", base, head, data=None).decode().strip()
    paths = git(root, "diff", "--name-only", "--no-renames", "-z", merge, head, data=None).decode("utf-8")
    return sorted(set(paths.split("\0")) - {""}), merge


def documentation(path):
    name = Path(path).name.lower()
    return path.startswith(("docs/", "tests/", ".github/ISSUE_TEMPLATE/")) or \
        name.endswith(".md") or name in {"license", "copying"}


def plugins(root):
    result = {}
    for kind in ("managed", "specialized"):
        for file in (root / "plugins" / kind).glob("*/extension.json"):
            manifest = json.loads(file.read_bytes())
            result[manifest["extensionId"]] = {"kind": kind, "frontend": manifest.get("frontend") is not None, "specialized": manifest.get("specialized") is not None,
                                                 "path": file.parent.relative_to(root).as_posix()}
    if not result:
        raise ValueError("Plugin production declarations are missing")
    return result


def public_schema_names(root):
    exports_path = root / "contracts/sdk-exports.json"
    if not exports_path.is_file():
        return None
    exports = json.loads(exports_path.read_bytes())
    names = set(exports.get("pluginRoots", [])) | set(exports.get("sharedDocuments", []))
    for reference in exports.get("sharedFragments", []):
        names.add(reference.partition("#")[0])
    return names


def host_scope(paths, root):
    scope = {"projects": [], "web": False, "desktop": False, "extensions": []}
    projects = set()
    host_projects = ["NexusPipeline." + name for name in ("Host", "Launcher", "Installer", "Maintenance", "Uninstaller")]
    public_schemas = public_schema_names(Path(__file__).resolve().parent.parent if root is None else root)
    for path in paths:
        if documentation(path):
            continue
        if path.startswith("apps/web/"):
            scope["web"] = True
        elif path.startswith("apps/desktop/"):
            scope["desktop"] = True
        elif path.startswith("apps/installer/"):
            projects.add("NexusPipeline.Installer")
        elif path.startswith("apps/uninstaller/"):
            projects.add("NexusPipeline.Uninstaller")
        elif path.startswith("apps/launcher/"):
            projects.add("NexusPipeline.Launcher")
        elif path == "contracts/web-roots.json":
            scope["web"] = True
        elif path.startswith("contracts/schemas/"):
            name = path.removeprefix("contracts/schemas/")
            projects.update(host_projects)
            scope["web"] = True
            if public_schemas is None or name in public_schemas:
                scope["extensions"] = DEFAULTS
        elif path.startswith(("sdk/", "contracts/")):
            projects.update(host_projects)
            scope.update(web=True, extensions=DEFAULTS)
        elif path.startswith(("src/", "apps/host/", "apps/maintenance/")):
            projects.update(host_projects)
        else:
            projects.update(host_projects)
            scope.update(web=True, desktop=True, extensions=DEFAULTS)
    scope["projects"] = sorted(projects)
    scope["web"] |= "NexusPipeline.Host" in projects
    return scope


def make_plan(root, kind, base, head, checkout, local, partner_root):
    if kind != "host":
        raise ValueError("This CI owner accepts only the host repository")
    paths, merge = difference(root, base, head, checkout, local)
    scope = host_scope(paths, root)
    partner_kind = "plugins"
    partner_required = bool(scope["extensions"])
    partner = None
    if partner_required:
        if local:
            if partner_root is None:
                raise ValueError("Local production plans require an explicit partner root")
            partner = {"repository": REPOSITORIES[partner_kind], "ref": "local-uncommitted",
                       "source": source_identity(partner_root, commit=None)}
        else:
            url = "https://github.com/" + REPOSITORIES[partner_kind] + ".git"
            values = git(root, "ls-remote", "--exit-code", url, "refs/heads/next", data=None).decode().splitlines()
            if len(values) != 1:
                raise ValueError("Partner next is unavailable")
            partner = {"repository": REPOSITORIES[partner_kind], "ref": "refs/heads/next",
                       "commit": full_sha(values[0].split()[0])}
    production = bool(scope["projects"] or scope["web"] or scope["desktop"] or scope["extensions"])
    return {"format": "nexus.ci.plan", "version": 1, "kind": kind, "repository": REPOSITORIES[kind],
            "qualification": "local-plan-only" if local else "pull-request-check-only", "publishable": False,
            "base": base, "head": head, "checkout": checkout, "mergeBase": merge,
            "source": source_identity(root, None if local else checkout), "changedPaths": paths,
            "forbiddenChanges": [], "scope": scope, "partner": partner,
            "partnerRequired": partner_required, "dotnetRequired": bool(scope["projects"] or scope["extensions"]),
            "nodeRequired": production, "productionRequired": production}


def verify_plan(root, plan):
    if plan.get("format") != "nexus.ci.plan" or plan.get("version") != 1 or plan.get("publishable") is not False or \
            plan.get("qualification") != "pull-request-check-only":
        raise ValueError("Only a fixed clean PR plan can execute the PR production check")
    if plan.get("kind") != "host" or plan.get("repository") != REPOSITORIES["host"]:
        raise ValueError("PR plan repository identity differs")
    paths, merge = difference(root, plan["base"], plan["head"], plan["checkout"], False)
    if plan.get("forbiddenChanges") != []:
        raise ValueError("Stable generated catalog, state and packages are publisher-owned")
    scope = host_scope(paths, root)
    if paths != plan["changedPaths"] or merge != plan["mergeBase"] or scope != plan["scope"] or \
            source_identity(root, plan["checkout"]) != plan["source"]:
        raise ValueError("PR source or production scope changed after planning")
    required = {"productionRequired": bool(scope["projects"] or scope["web"] or scope["desktop"] or scope["extensions"]),
                "partnerRequired": bool(scope["extensions"]),
                "dotnetRequired": bool(scope["projects"] or scope["extensions"])}
    required["nodeRequired"] = required["productionRequired"]
    if any(plan.get(name) is not value for name, value in required.items()) or \
            (plan["partner"] is not None) != required["partnerRequired"]:
        raise ValueError("PR toolchain or partner selection differs from its production scope")
    if required["partnerRequired"]:
        partner = plan["partner"]
        other = "plugins"
        if set(partner) != {"repository", "ref", "commit"} or partner["repository"] != REPOSITORIES[other] or \
                partner["ref"] != "refs/heads/next":
            raise ValueError("PR partner does not use the fixed official next source")
        full_sha(partner["commit"])
def local_scope(host, partner, mode):
    from product_publish import PROJECTS
    declarations = plugins(partner)
    if mode == "acceptance":
        return dict(projects=["NexusPipeline." + name for name in PROJECTS], extensions=sorted(declarations),
                    web=True, desktop=True)
    host_changes = difference(host, None, None, None, True)[0]
    plugin_changes = difference(partner, None, None, None, True)[0]
    prior = git(partner, "ls-tree", "-rz", "--name-only", "HEAD", "--", "plugins", data=None).decode("utf-8").split("\0")
    removed = {path.rsplit("/", 1)[0] for path in prior if re.fullmatch(
        r"plugins/(?:managed|specialized)/[^/]+/extension\.json", path) and not (partner / path).exists()}
    scope = host_scope(host_changes, host)
    selection = set(declarations) if scope["extensions"] else set()
    for path in plugin_changes:
        matched = {name for name, value in declarations.items() if path.startswith(value["path"] + "/")}
        if matched:
            selection.update(matched)
        elif any(path.startswith(directory + "/") and not (partner / path).exists() for directory in removed):
            continue
        elif path.startswith("plugins/managed/frontend-ui/"):
            selection.update(name for name, value in declarations.items() if value["frontend"])
        elif path.startswith("adapter-runtime/"):
            selection.update(name for name, value in declarations.items() if value["specialized"])
        elif not path.startswith(("docs/", "tests/", "metadata/", "packages/")) and path != "catalog.json" and not path.endswith(".md"):
            selection.update(declarations)
    return dict(scope, extensions=sorted(selection), changedPaths=dict(host=host_changes, plugins=plugin_changes))


if __name__ == "__main__":
    raise SystemExit(main())
