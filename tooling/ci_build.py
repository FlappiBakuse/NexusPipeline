"""Execute a fixed PR production closure through the existing product owners."""
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import subprocess
import sys
import time

from ci_assets import desktop_archive
from ci_plan import REPOSITORIES, full_sha, source_identity, verify_plan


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

    def save():
        (output / "report.json").write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

    def run(label, command, cwd):
        started = time.monotonic()
        log = output / (label + ".log")
        with log.open("w", encoding="utf-8") as stream:
            result = subprocess.run(command, cwd=cwd, env=environment, stdout=stream, stderr=subprocess.STDOUT)
        report["commands"].append({"label": label, "command": command, "cwd": str(cwd),
            "exitCode": result.returncode, "seconds": time.monotonic() - started, "log": str(log)})
        save()
        if result.returncode:
            raise ValueError("Production input failed: " + label + "; see " + str(log))
        return log.read_text(encoding="utf-8")

    def python(label, repository, script, *arguments):
        return run(label, [sys.executable, "-B", str(repository / script), *map(str, arguments)], repository)

    save()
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
            package_plugins(python, run, host, consumer, build, output, scope["extensions"], report,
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
        save()


def package_plugins(python, run, host, consumer, build, output, selected, report, *,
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
