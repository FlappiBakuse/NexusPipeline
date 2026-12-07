"""Create source-bound Host candidate data or verify an original Actions artifact."""
import argparse
import hashlib
import json
import os
import re
import shutil
import urllib.error
import urllib.parse
import zipfile
from ci_plan import source_identity
from pathlib import Path
from release_candidate import POLICIES, extract, inventory, parse, positive, require, resolve_candidate, sha, validate
from release_github import GitHub


def external(output, roots):
    require(output.is_absolute(), "Release output requires an explicit absolute path")
    output = output.absolute()
    for path in (output, *output.parents):
        require(not path.is_symlink() and not path.is_junction(), "Release output traverses a link")
    output = output.resolve()
    for root in roots:
        root = root.resolve(strict=True)
        require(root != output and root not in output.parents and output not in root.parents,
                "Release output must be disjoint from all source inputs")
    require(not output.exists(), "Release output requires a new owned directory")
    return output


def producer(kind):
    policy = POLICIES[kind]
    require(os.environ.get("GITHUB_REPOSITORY") == policy["repository"] and
            os.environ.get("GITHUB_EVENT_NAME") == "workflow_dispatch" and os.environ.get("GITHUB_REF") == "refs/heads/main",
            "Candidate creation requires the official manual main workflow")
    workflow = policy["repository"] + "/" + policy["workflow"] + "@refs/heads/main"
    require(os.environ.get("GITHUB_WORKFLOW_REF") == workflow, "Candidate control workflow differs")
    return {"repository": policy["repository"], "workflow": policy["workflow"],
            "workflowCommit": sha(os.environ.get("GITHUB_SHA")), "runId": positive(int(os.environ.get("GITHUB_RUN_ID", "0"))),
            "runAttempt": positive(int(os.environ.get("GITHUB_RUN_ATTEMPT", "0")))}


def create_host(args):
    source = source_identity(args.source_root.resolve(strict=True), sha(args.source_commit))
    partner = source_identity(args.partner_root.resolve(strict=True), sha(args.partner_commit))
    assets = parse(args.assets_receipt.read_bytes())
    require(assets.get("status") == "PASS_THREE_ASSETS_BUILT_NOT_QUALIFIED" and assets.get("profile") == "production",
            "Candidate requires completed production assets")
    assembly_path = Path(assets["assembly"]["path"])
    import hashlib
    require(hashlib.sha256(assembly_path.read_bytes()).hexdigest() == assets["assembly"]["sha256"], "Asset assembly receipt changed")
    assembly = parse(assembly_path.read_bytes())
    require(assembly.get("status") == "PASS_APPLICATION_ASSEMBLED" and assembly.get("profile") == "production" and
            assembly["source"]["sourceSnapshotHash"] == source["sourceSnapshotHash"], "Candidate source differs from compiled assembly")
    output = external(args.output, [args.source_root, args.partner_root, args.assets_receipt.parent])
    control = producer("host")
    output.mkdir(parents=True)
    for item in assets["assets"]:
        from release_candidate import member_path
        require(len(member_path(item["name"]).parts) == 1, "Host asset is not a basename")
        shutil.copyfile(args.assets_receipt.parent / item["name"], output / item["name"])
    files = inventory(output)
    require(sorted(files.values(), key=lambda item: item["path"]) == sorted([
        {"path": item["name"], "sizeBytes": item["sizeBytes"], "sha256": item["sha256"]} for item in assets["assets"]],
        key=lambda item: item["path"]), "Candidate asset bytes differ from their producer receipt")
    candidate = {"format": "nexus.release.candidate", "version": 1, "profile": "production", "kind": "host",
        "producer": control, "source": source, "partner": {"repository": POLICIES["stable"]["repository"], "identity": partner},
        "files": [files[name] for name in sorted(files)], "release": {"tag": "v0.18.0", "assets": sorted(files)}}
    host_plan(output, {"candidate": candidate})
    require(source_identity(args.source_root.resolve(), args.source_commit) == source and
            source_identity(args.partner_root.resolve(), args.partner_commit) == partner, "Candidate inputs changed during assembly")
    (output / "candidate.json").write_text(json.dumps(candidate, ensure_ascii=False, indent=2) + "\n", encoding="utf-8", newline="\n")
    return {"status": "CANDIDATE_CREATED_NOT_QUALIFIED", "remoteWritten": False, "candidate": str(output / "candidate.json")}


def verify_original(args):
    root = Path(__file__).resolve().parent.parent
    output = external(args.output, [root])
    api = GitHub(token=None)
    provenance = resolve_candidate(api.fetch, args.kind, args.run_id, args.writer_id, args.artifact_id)
    if args.publish:
        control = producer(args.kind)
        require(control == provenance["writer"], "Publisher control differs from the current server-owned writer run")
        source_identity(root, control["workflowCommit"])
    output.mkdir(parents=True)
    (output / "provenance.json").write_text(json.dumps(provenance, indent=2) + "\n", encoding="utf-8")
    result = {"status": "RUNNING", "remoteWritten": False}
    try:
        archive = output / "candidate.zip"
        api.download(f"repos/{provenance['repository']}/actions/artifacts/{provenance['artifactId']}/zip", archive,
                     provenance["artifactSizeBytes"], provenance["artifactDigest"].removeprefix("sha256:"))
        directory = extract(archive, output / "candidate")
        verified = validate(directory, provenance, api.fetch)
        result = publish_host(api, directory, verified, output / "readback", args.publish)
    except Exception:
        result["status"] = "FAIL"
        raise
    finally:
        (output / "result.json").write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    candidate = commands.add_parser("host-candidate")
    for name in ("source-root", "partner-root", "assets-receipt", "output"):
        candidate.add_argument("--" + name, type=Path, required=True)
    for name in ("source-commit", "partner-commit"):
        candidate.add_argument("--" + name, required=True)
    verify = commands.add_parser("publish-only")
    verify.add_argument("--kind", choices=["host"], required=True)
    for name in ("run-id", "writer-id"):
        verify.add_argument("--" + name, type=int, required=True)
    verify.add_argument("--artifact-id", type=int)
    verify.add_argument("--output", type=Path, required=True)
    verify.add_argument("--publish", action="store_true")
    args = parser.parse_args()
    print(json.dumps(create_host(args) if args.command == "host-candidate" else verify_original(args), ensure_ascii=False, indent=2))


def assets(fetch, repository, release_id):
    result = {}
    for page in range(1, 101):
        values = fetch(f"repos/{repository}/releases/{positive(release_id)}/assets?per_page=100&page={page}")
        require(type(values) is list and len(values) <= 100, "Invalid release asset collection")
        for value in values:
            require(type(value) is dict and type(value.get("name")) is str and value["name"] not in result,
                    "Duplicate or malformed release asset")
            positive(value.get("id"))
            result[value["name"]] = value
        if len(values) < 100:
            return result
    raise ValueError("Release asset collection exceeds its pagination budget")


def tag_source(fetch, repository, tag):
    require(re.fullmatch(r"v[0-9]+\.[0-9]+\.[0-9]+", tag), "Invalid Host release tag")
    prefix = "repos/" + repository
    value = fetch(prefix + "/git/ref/tags/" + tag).get("object", {})
    for _ in range(8):
        if value.get("type") == "commit":
            return value.get("sha")
        require(value.get("type") == "tag" and re.fullmatch("[0-9a-f]{40}", str(value.get("sha"))),
                "Release tag is not a commit or annotated tag")
        value = fetch(prefix + "/git/tags/" + value["sha"]).get("object", {})
    raise ValueError("Release tag indirection exceeds its bound")


def host_plan(directory, verified):
    candidate = verified["candidate"]
    require(candidate["kind"] == "host", "Host publisher requires a Host candidate")
    plan = candidate["release"]
    require(set(plan) == {"tag", "assets"} and plan["tag"] == "v0.18.0", "Unexpected Host release plan")
    names = {"NexusPipeline-v0.18.0-win-x64-" + suffix for suffix in ("Setup.exe", "Portable.zip", "Update.zip")}
    files = {item["path"]: item for item in candidate["files"]}
    require(type(plan["assets"]) is list and len(plan["assets"]) == 3 and set(plan["assets"]) == names and
            set(files) == names, "Host candidate must contain exactly the three public assets")
    for name in sorted(names):
        path = directory / name
        if name.endswith(".exe"):
            with path.open("rb") as stream:
                require(stream.read(2) == b"MZ", "Setup is not a Windows executable")
        else:
            with zipfile.ZipFile(path) as archive:
                entries = archive.namelist()
                require(len(entries) == len(set(item.casefold() for item in entries)) and archive.testzip() is None,
                        "Host ZIP contains repeated or damaged members")
                required = {"NexusPipeline.exe", "NexusPipeline.update.exe", "README.md",
                            "resources/payload-manifest.json", "resources/desktop/NexusPipeline.Launcher.exe", "package-info/recipe.json"}
                require(required <= set(entries) and not any(item.startswith("application/") for item in entries),
                        "Host ZIP differs from the public payload layout")
    return plan, files


def readback(api, repository, release_id, expected, record, output):
    identity = positive(record.get("id"))
    current = api.fetch(f"repos/{repository}/releases/assets/{identity}")
    require(current.get("id") == identity and current.get("name") == expected["path"] and
            current.get("state") == "uploaded" and current.get("size") == expected["sizeBytes"] and
            current.get("digest") == "sha256:" + expected["sha256"], "Release asset server identity differs")
    destination = output / (str(identity) + "-" + expected["sha256"])
    api.download(f"repos/{repository}/releases/assets/{identity}", destination, expected["sizeBytes"], expected["sha256"])
    with destination.open("rb") as stream:
        require(hashlib.file_digest(stream, "sha256").hexdigest() == expected["sha256"] and
                destination.stat().st_size == expected["sizeBytes"], "Release asset readback bytes differ")
    return {"id": identity, "name": current["name"], "sizeBytes": current["size"], "sha256": expected["sha256"]}


def publish_host(api, directory, verified, output, publish):
    plan, files = host_plan(directory, verified)
    repository = verified["provenance"]["repository"]
    source = verified["source"]["sourceCommit"]
    require(tag_source(api.fetch, repository, plan["tag"]) == source, "Existing release tag differs from candidate source")
    result = {"status": "VERIFIED_NOT_PUBLISHED", "remoteWritten": False,
              "sourceCommit": source, "tag": plan["tag"]}
    if not publish:
        return result
    prefix = "repos/" + repository + "/releases"
    try:
        release = api.fetch(prefix + "/tags/" + urllib.parse.quote(plan["tag"], safe=""))
    except urllib.error.HTTPError as error:
        if error.code != 404:
            raise
        release = api.request(prefix, "POST", {"tag_name": plan["tag"], "target_commitish": source,
            "name": "NexusPipeline " + plan["tag"], "draft": True, "prerelease": True,
            "body": "NexusPipeline " + plan["tag"]}, accept='application/vnd.github+json', limit=8388608)
    release_id = positive(release.get("id"))
    require(release.get("tag_name") == plan["tag"] and release.get("prerelease") is True,
            "Release identity differs from the candidate")
    current = assets(api.fetch, repository, release_id)
    require(set(current) <= set(files) and (release.get("draft") is True or set(current) == set(files)),
            "Release contains unexpected assets or an incomplete public asset set")
    verified_assets = []
    for name in sorted(files):
        record = current.get(name)
        if record is None:
            record = api.upload(repository, release_id, directory / name, name)
        verified_assets.append(readback(api, repository, release_id, files[name], record, output / "first"))
    final = assets(api.fetch, repository, release_id)
    require(set(final) == set(files), "Release public whitelist changed during upload")
    for name in sorted(files):
        original = next(item for item in verified_assets if item["name"] == name)
        require(final[name].get("id") == original["id"], "Release asset identity changed after upload")
        readback(api, repository, release_id, files[name], final[name], output / "final")
    require(tag_source(api.fetch, repository, plan["tag"]) == source, "Release tag changed before publication")
    api.request(prefix + "/" + str(release_id), "PATCH", {"draft": False, "prerelease": True}, accept='application/vnd.github+json', limit=8388608)
    published = api.fetch(prefix + "/" + str(release_id))
    require(published.get("id") == release_id and published.get("tag_name") == plan["tag"] and
            published.get("draft") is False and published.get("prerelease") is True,
            "Release did not reach its public prerelease state")
    return {**result, "status": "PUBLISHED", "remoteWritten": True, "releaseId": release_id, "assets": verified_assets}


if __name__ == "__main__":
    main()
