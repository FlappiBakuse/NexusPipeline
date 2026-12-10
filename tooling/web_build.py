"""Prepare locked Web inputs and build the Host's app assets."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
from uuid import uuid4

from build_product import build_environment, fast_fingerprint, fast_sources, update_export
from source_snapshot import digest, external_directory, tree_files, write_json


LOCK_REPAIR = (
    "核对 apps/web/package.json 的依赖精确版本。确认变更后执行 "
    "python -B tooling/web_build.py --update-lock --output D:/Projects/Temp/nexus-web-lock，"
    "由 npm 重新生成 apps/web/package-lock.json。"
)
BUILD_VERIFY = "python -B tooling/web_build.py --output D:/Projects/Temp/nexus-web-build"


def web_guidance(reason, repair, verify=BUILD_VERIFY):
    return (
        f"  原因: {reason}\n"
        "  禁止绕过: 不得手改 package-lock.json、跳过锁核验或关闭构建门禁。\n"
        f"  替代方案: {repair}\n"
        f"  复验命令: {verify}"
    )


def web_error(reason, repair, verify=BUILD_VERIFY):
    return ValueError(f"{reason}\n{web_guidance(reason, repair, verify)}")


def verify_lock(root):
    project = root / "apps/web"
    try:
        package = json.loads((project / "package.json").read_bytes())
        lock = json.loads((project / "package-lock.json").read_bytes())
        identity_matches = (lock.get("lockfileVersion"), lock.get("name"), lock.get("version")) == (
            3, package["name"], package["version"]
        )
        drift = [group for group in ("dependencies", "devDependencies")
                 if lock["packages"][""][group] != package[group]] if identity_matches else []
    except (OSError, ValueError, KeyError, AttributeError, TypeError) as error:
        raise web_error(f"Invalid Web dependency inputs: {error}", LOCK_REPAIR,
                        "python -B tooling/web_build.py --check-lock") from error
    if not identity_matches:
        raise web_error("Web native dependency lock identity differs", LOCK_REPAIR,
                        "python -B tooling/web_build.py --check-lock")
    if drift:
        raise web_error("Web dependency pins differ from their native lock: " + ", ".join(drift),
                        LOCK_REPAIR, "python -B tooling/web_build.py --check-lock")



def sync_web(root, work):
    from fast_build import read, sync_files
    paths = fast_sources(root, ("apps/web", "sdk/frontend/src"),
                         ("apps/desktop/startup-content.css", "apps/desktop/nexuspipeline.ico"))
    marker = work / "owned-source.json"
    files = {name: entry[0] for name, entry in paths.items()}
    before = read(marker) or []
    if work.exists() and not marker.exists() and any(work.iterdir()):
        raise web_error("Web workspace must be new or owned", "指定一个新的仓外 --output 目录或复用本仓拥有的构建槽。")
    sync_files(work, files, before)
    write_json(marker, list(files))
    return paths


def npm_command(node, *args):
    path = Path(node).parent / "node_modules/npm/bin/npm-cli.js"
    return [node, str(path), *args] if path.is_file() else [shutil.which("npm"), *args]


def fast_web(host, work, env, node, previous, *, force):
    from fast_build import command
    from fast_build import sync_files
    inputs = fast_sources(host, ("apps/web", "sdk/frontend/src"),
                          ("apps/desktop/startup-content.css", "apps/desktop/nexuspipeline.ico"))
    signature = fast_fingerprint(inputs)
    project = work / "apps/web"
    dist = project / "dist"
    if not force and signature == previous.get("signature") and (dist / "index.html").is_file():
        return dist, previous, "REUSED"
    files = {name: item[0] for name, item in inputs.items()}
    sync_files(work, files, previous.get("files", ()))
    lock = digest((project / "package-lock.json").read_bytes())
    vite = project / "node_modules/vite/bin/vite.js"
    if lock != previous.get("dependencies") or not vite.is_file():
        command(npm_command(node, "ci", "--ignore-scripts", "--no-audit", "--no-fund"), project, env, work / "npm.log")
    command([node, str(vite), "build"], project, env, work / "vite.log")
    if not (dist / "index.html").is_file():
        raise web_error("Fast Web build did not produce its entry", "查看构建槽内 vite.log 并修复 Web 入口配置。")
    return dist, dict(signature=signature, dependencies=lock, files=list(files)), "BUILT"


def build_web(root, output, update_lock, source, prepare_only):
    output = external_directory(root, output)
    source = source or update_export(root, output, captured=None)
    frozen = Path(source["exportRoot"])
    work = output / "web-workspace"
    run = output / "web-runs" / uuid4().hex
    run.mkdir(parents=True)
    paths = sync_web(frozen, work)
    project = work / "apps/web"
    env = build_environment(output)
    env.setdefault("npm_config_cache", str(output.parent / "cache/npm"))
    node = shutil.which("node")
    if not node:
        raise web_error("Node is required for Web builds", "通过项目工具链提供 Node 和 npm 后复验。")
    lock = project / "package-lock.json"
    marker = project / "node_modules/.nexus-lock"
    dependencies = digest(lock.read_bytes())
    steps = []
    if update_lock:
        steps.append(("preparation", npm_command(node, "install", "--package-lock-only", "--ignore-scripts", "--no-audit", "--no-fund")))
    elif not marker.is_file() or marker.read_text() != dependencies:
        steps.append(("preparation", npm_command(node, "ci", "--ignore-scripts", "--no-audit", "--no-fund")))
    if not prepare_only and not update_lock:
        modules = project / "node_modules"
        tool = frozen / "tooling"
        steps += [
            ("lint", [node, str(tool / "frontend_theme.mjs"), "--root", str(frozen), "--modules", str(modules)]),
            ("typecheck", [node, str(modules / "vue-tsc/bin/vue-tsc.js"), "--noEmit"]),
            ("build", [node, str(modules / "vite/bin/vite.js"), "build"]),
        ]
    stages = dict.fromkeys(("preparation", "lint", "typecheck", "build", "test"), "NOT_RUN")
    code = 0
    for index, (stage, command) in enumerate(steps):
        path = run / f"{index}-{stage}.log"
        with path.open("wb") as stream:
            code = subprocess.run(command, cwd=project, env=env, stdout=stream, stderr=subprocess.STDOUT).returncode
        print(path.read_text(encoding="utf-8", errors="replace"), end="", flush=True)
        stages[stage] = "FAIL" if code else "PASS"
        if code:
            repairs = {
                "preparation": "核对 Node/npm、依赖下载和锁定版本。" + LOCK_REPAIR,
                "lint": "按 lint 诊断修复源码，主题色引用 theme.css 中的 --nx-* 令牌。",
                "typecheck": "修复 vue-tsc 报告的类型错误，保持 Web 契约对齐。",
                "build": "按 Vite 日志修复入口、导入或资源配置。",
            }
            flag = " --update-lock" if update_lock else " --prepare-only" if prepare_only else ""
            print(web_guidance(f"Web {stage} failed ({code}): {path}", repairs[stage], BUILD_VERIFY + flag),
                  file=sys.stderr)
            break
        if stage == "preparation" and not update_lock:
            marker.write_text(dependencies, encoding="utf-8")
    if not code and update_lock:
        if (root / "apps/web/package.json").read_bytes() != (project / "package.json").read_bytes():
            raise web_error("Web dependency pins changed during lock resolution", LOCK_REPAIR)
        (root / "apps/web/package-lock.json").write_bytes(lock.read_bytes().replace(b"\r\n", b"\n"))
    dist = project / "dist"
    receipt = dict(status="FAIL" if code else "PASS", source=source, responsibilities=stages,
                   output=str(project if prepare_only else dist), componentInputs=dict(sha256=fast_fingerprint(paths)))
    if not code and not update_lock and not prepare_only:
        receipt["artifacts"] = artifact_records(dist)
    write_json(run / "receipt.json", receipt)
    write_json(output / ("web-preparation.json" if prepare_only else "web-receipt.json"), receipt)
    return code


def artifact_records(directory):
    from source_snapshot import hash_file
    directory = Path(directory)
    rows = [dict(path=path.relative_to(directory).as_posix(), sizeBytes=info.st_size, sha256=hash_file(path))
            for path, info in sorted(tree_files(directory, excluded=()))]
    if not rows:
        raise web_error("Browser assets are missing", "查看构建日志，修复 Vite 输入或输出目录配置。")
    return rows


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
