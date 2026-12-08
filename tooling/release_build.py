"""Build signed release assets and qualify official Host candidates."""
import argparse
from base64 import b64decode
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import time
from types import SimpleNamespace
from ci_check import desktop_archive, download
from ci_check import command_runner, external, package_plugins
from ci_check import plugins, source_identity
from release_github import GitHub
from release_candidate import require, sha, verify_source
from version_guard import emit as emit_versions, inspect as inspect_versions
import re
import shutil
import urllib.error
import urllib.parse
import zipfile
from ci_check import source_identity
from release_candidate import POLICIES, extract, inventory, parse, positive, require, resolve_candidate, sha, validate
from copy import deepcopy
from datetime import datetime
from urllib.parse import urlsplit
import uuid
from source_snapshot import hash_file
from desktop_bundle import require_no_links, safe_name
from source_snapshot import digest, source_files, write_json, external_directory, ordinary_path
from artifact_lock import artifact_lock
from source_snapshot import write_json


def build(args):
    host = args.source_root.resolve(strict=True)
    partner = args.partner_root.resolve(strict=True)
    require(not emit_versions(inspect_versions(host, full=True)), 'Host version guard failed')
    control = producer('host')
    source = source_identity(host, sha(args.source_commit))
    plugin_source = source_identity(partner, sha(args.partner_commit))
    api = GitHub(token=None)
    verify_source(api.fetch, control['repository'], source, branch='main')
    verify_source(api.fetch, 'FlappiBakuse/NexusPipeline-Plugins', plugin_source, branch='main')
    output = external(host, partner, args.output)
    report = dict(status='RUNNING', source=source, partner=plugin_source, commands=[])
    environment = os.environ.copy()
    environment.pop('NEXUS_SIGNING_KEY', None)
    temporary = output / 'tmp'
    temporary.mkdir()
    environment.update(TEMP=str(temporary), TMP=str(temporary), PYTHONDONTWRITEBYTECODE='1')
    environment.setdefault('npm_config_cache', str(output / 'cache/npm'))

    run, python = command_runner(output, environment, report, "build.json")
    key = output / 'signing-key.der'
    try:
        encoded_key = os.environ.get('NEXUS_SIGNING_KEY')
        require(bool(encoded_key), 'Production signing identity is not configured')
        try:
            signing_key = b64decode(encoded_key, validate=True)
        except ValueError as error:
            raise ValueError('Production signing identity must be base64-encoded PKCS#8 DER') from error
        trust = json.loads((host / 'src/platform/Security/release-trust.json').read_bytes())
        require(trust.get('state') != 'unconfigured', 'Production release trust is not configured')
        build_root = output / 'host-build'
        python('host-production', host, 'tooling/nexus.py', 'build', '--profile', 'production', '--output', build_root,
               '--git-commit', args.source_commit)
        compile_receipt = build_root / 'runs' / json.loads((build_root / 'build-receipt.json').read_bytes())['runId'] / 'build-receipt.json'
        package_plugins(python, host, partner, build_root, output, sorted(plugins(partner)), report,
                        git_commit=args.partner_commit, jobs=args.jobs, maa_archive=args.maa_archive, release=True)
        digest = lambda path: hashlib.sha256(path.read_bytes()).hexdigest()
        sdk = Path(report['sdkReceipt'])
        package_set = output / 'package-set.json'
        package_set.write_text(json.dumps(dict(status='PASS', sdkReceiptSha256=digest(sdk), runs=[
            dict(label=item['extensionId'] + '-package', receipt=item['receipt'], sha256=digest(Path(item['receipt'])))
            for item in report['packages']]), indent=2) + '\n', encoding='utf-8')
        with key.open('xb') as stream:
            stream.write(signing_key)
        python('signed-bundle', host, 'tooling/release_build.py', 'store-catalog', '--package-set', package_set,
            '--distribution-catalog', partner / 'catalog.json', '--output', output / 'store', '--key', key,
            '--node', 'node', '--key-id', args.key_id, '--metadata-root', args.metadata_root,
            '--artifact-root', args.artifact_root, '--generation', args.generation, '--sequence', args.sequence,
            '--published-at', args.published_at, '--profile', 'production')
        key.unlink()
        archive = args.electron_archive or desktop_archive(host, output / 'binary-inputs')
        python('product-publish', host, 'tooling/nexus.py', 'product-publish', '--profile', 'production',
               '--build-root', build_root, '--output', output / 'publication', '--runtime-archive', archive,
               '--build-receipt', compile_receipt, '--jobs', args.jobs)
        python('product-assemble', host, 'tooling/nexus.py', 'product-assemble', '--publication-root', output / 'publication',
               '--output', output / 'application', '--bundle-root', output / 'store')
        installer = download('https://github.com/jrsoftware/issrc/releases/download/is-6_7_3/innosetup-6.7.3.exe',
            output / 'binary-inputs/inno.exe', '9c73c3bae7ed48d44112a0f48e66742c00090bdb5bef71d9d3c056c66e97b732', size=None)
        compiler = output / 'compiler'
        run('installer-compiler', [str(installer), '/PORTABLE=1', '/DIR=' + str(compiler), '/VERYSILENT',
                                  '/SUPPRESSMSGBOXES', '/NORESTART'], output)
        python('product-assets', host, 'tooling/asset_qualification.py', 'build-assets', '--assembly-root', output / 'application',
               '--output', output / 'assets', '--compiler', compiler / 'ISCC.exe')
        result = create_host(SimpleNamespace(source_root=host, partner_root=partner, source_commit=args.source_commit,
            partner_commit=args.partner_commit, assets_receipt=output / 'assets/assets-receipt.json', output=output / 'candidate'))
        report.update(result)
        return report
    except Exception as error:
        report.update(status='FAIL', error=str(error))
        raise
    finally:
        if key.exists():
            key.unlink()
        write_json(output / "build.json", report)


def release_arguments(parser):
    for name in ('source-commit', 'partner-commit', 'key-id', 'metadata-root', 'artifact-root', 'generation', 'sequence', 'published-at'):
        parser.add_argument('--' + name, required=True)


def main():
    if sys.argv[1:2] == ["store-catalog"]:
        return catalog_main(sys.argv[2:])
    if sys.argv[1:2] in (["host-candidate"], ["publish-only"]):
        return release_check(sys.argv[1:])
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ('source-root', 'partner-root', 'output'):
        parser.add_argument('--' + name, type=Path, required=True)
    release_arguments(parser)
    parser.add_argument('--jobs', type=int, default=2)
    parser.add_argument('--electron-archive', type=Path)
    parser.add_argument('--maa-archive', type=Path)
    print(json.dumps(build(parser.parse_args()), indent=2))


def release_output(output, roots):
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
    output = release_output(args.output, [args.source_root, args.partner_root, args.assets_receipt.parent])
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
    output = release_output(args.output, [root])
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


def release_check(argv):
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
    args = parser.parse_args(argv)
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


FIXTURE_PUBLIC = 'MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE6uyjBJaylz5W+08fYBHMupD7vnjEOsNOFQGlLksjWMd+NAK85+0rrHkg8zoubm64PNjUvrMV7JOhQKRVUdWDBg=='


SIGN_METADATA = """
import { readFileSync } from 'node:fs';
import { createPrivateKey, createPublicKey, sign, verify } from 'node:crypto';

const [keyPath, inputPath] = process.argv.slice(1);
if (!keyPath || !inputPath || process.argv.length !== 3) throw new Error('Explicit key and metadata paths required');
const bytes = readFileSync(keyPath);
const key = createPrivateKey({ key: bytes, format: 'der', type: 'pkcs8' });
if (key.asymmetricKeyType !== 'ec' || key.asymmetricKeyDetails?.namedCurve !== 'prime256v1') {
  throw new Error('P-256 signing key required');
}
const publicKey = createPublicKey(key);
const original = readFileSync(inputPath);
const signature = sign('sha256', original, { key, dsaEncoding: 'ieee-p1363' });
if (signature.length !== 64 || !verify('sha256', original, { key: publicKey, dsaEncoding: 'ieee-p1363' }, signature)) {
  throw new Error('Detached signature verification failed');
}
process.stdout.write(JSON.stringify({ signature: signature.toString('base64'),
  publicKey: publicKey.export({ type: 'spki', format: 'der' }).toString('base64') }));
"""


def metadata_root(value, profile):
    parsed = urlsplit(value)
    if (parsed.scheme != 'https' or not parsed.hostname or '.' not in parsed.hostname or parsed.port is not None or
            parsed.username or parsed.password or parsed.query or parsed.fragment or not parsed.path.endswith('/') or
            parsed.path == '/' or '%' in value or '\\' in value):
        raise ValueError('Explicit canonical HTTPS metadata roots required')
    if profile == 'production' and (parsed.hostname.endswith(('.test', '.invalid', '.example', '.local')) or
            parsed.hostname in ('example.com', 'example.org', 'example.net')):
        raise ValueError('Production metadata cannot use example hosts')
    return value


def package_inputs(path):
    record = json.loads(ordinary_path(path).read_bytes())
    if record['status'] != 'PASS':
        raise ValueError('Incomplete package set')
    result, identities, fingerprints = [], set(), set()
    for entry in record['runs']:
        if not entry['label'].endswith('-package'):
            continue
        raw = ordinary_path(entry['receipt']).read_bytes()
        if digest(raw) != entry['sha256']:
            raise ValueError('Package receipt changed')
        package = json.loads(raw)
        artifact = package['artifact']
        archive = ordinary_path(artifact['path'])
        if (package['status'] != 'PASS' or package['sdkReceiptSha256'] != record['sdkReceiptSha256'] or
                archive.stat().st_size != artifact['sizeBytes'] or hash_file(archive) != artifact['sha256']):
            raise ValueError('Package is not bound to the complete SDK package set')
        with zipfile.ZipFile(archive) as payload, payload.open('manifest.json') as member:
            manifest_bytes = member.read(262145)
        if len(manifest_bytes) > 262144 or digest(manifest_bytes) != package['manifestSha256']:
            raise ValueError('Package manifest changed')
        manifest = json.loads(manifest_bytes)
        extension = manifest['extensionId']
        fingerprint = manifest['contractFingerprint']
        if extension != package['extensionId'] or fingerprint != package['contractFingerprint'] or manifest['sdkVersion'] != '0.1.0':
            raise ValueError('Package manifest differs from its SDK receipt')
        if extension in identities:
            raise ValueError('Duplicate extension in the store package set')
        identities.add(extension)
        fingerprints.add(fingerprint)
        result.append((package, manifest, archive))
    if not 1 <= len(result) <= 64 or len(fingerprints) != 1:
        raise ValueError('A bounded package set with one SDK fingerprint is required')
    return result


def create_catalog(args):
    output = external_directory(Path(__file__).resolve().parent.parent, args.output)
    with artifact_lock(output):
        return assemble_catalog(args)


def release_metadata(path, packages, profile):
    if path is None:
        if profile == 'production':
            raise ValueError('Production signing requires the stable distribution catalog')
        return {}
    require_no_links(path)
    document = json.loads(path.read_bytes())
    if type(document.get('schemaVersion')) is not int or document['schemaVersion'] != 1 or document.get('repository') != 'FlappiBakuse/NexusPipeline-Plugins':
        raise ValueError('Distribution catalog owner differs')
    if document.get('channel', 'stable') != 'stable':
        raise ValueError('Stable signing cannot consume preview metadata')
    entries = document.get('plugins')
    if not isinstance(entries, list) or len(entries) != len(packages):
        raise ValueError('Distribution catalog package set differs')
    by_id = {entry['name']: entry for entry in entries}
    if len(by_id) != len(entries) or set(by_id) != {manifest['extensionId'] for _, manifest, _ in packages}:
        raise ValueError('Distribution catalog identities differ')
    result = {}
    for package, manifest, _ in packages:
        entry = by_id[manifest['extensionId']]
        for key, expected in (('artifactName', manifest['artifactName']), ('version', manifest['packageVersion']),
                              ('sha256', package['artifact']['sha256']), ('sizeBytes', package['artifact']['sizeBytes']),
                              ('manifestSha256', package['manifestSha256'])):
            if entry.get(key) != expected:
                raise ValueError('Distribution catalog package differs: ' + key)
        metadata = deepcopy(entry.get('metadata'))
        authored = deepcopy(manifest.get('metadata'))
        if metadata is None or authored is None:
            if metadata != authored:
                raise ValueError('Distribution catalog metadata differs')
            continue
        for key in ('createdAt', 'updatedAt'):
            value = metadata.pop(key, None)
            authored.pop(key, None)
            if value is not None:
                if not isinstance(value, str) or not value.endswith('Z') or datetime.fromisoformat(value).utcoffset().total_seconds() != 0:
                    raise ValueError('Distribution metadata requires UTC dates')
        if metadata != authored:
            raise ValueError('Distribution catalog authored metadata differs')
        result[manifest['extensionId']] = deepcopy(entry['metadata'])
    return result


def assemble_catalog(args):
    channel = args.channel
    if channel == 'develop' and (args.profile != 'test' or args.key_id != 'fixture-only'):
        raise ValueError('Local develop catalogs require the test fixture signing identity')
    root = Path(__file__).resolve().parent.parent
    frozen_packages = getattr(args, 'frozen_packages', None)
    producer_sha256 = getattr(args, 'producer_sha256', None)
    frozen = frozen_packages is not None or producer_sha256 is not None
    if frozen and (args.profile != 'test' or frozen_packages is None or producer_sha256 is None):
        raise ValueError('Frozen inputs require a coordinated local test store')
    source = None if frozen else source_files(root, contents=None)
    generation = str(uuid.UUID(args.generation))
    if generation != args.generation or uuid.UUID(generation).int == 0 or not 1 <= args.sequence <= 9007199254740990:
        raise ValueError('Invalid store generation or sequence')
    if not re.fullmatch(r'[A-Za-z0-9._-]{1,80}', args.key_id):
        raise ValueError('Invalid key identity')
    if not args.published_at.endswith('Z') or datetime.fromisoformat(args.published_at).utcoffset().total_seconds() != 0:
        raise ValueError('An explicit UTC publication timestamp is required')
    metadata = metadata_root(args.metadata_root, args.profile)
    artifacts = metadata_root(args.artifact_root, args.profile)
    inputs = frozen_packages if frozen else package_inputs(args.package_set)
    released = release_metadata(getattr(args, 'distribution_catalog', None), inputs, args.profile)
    output = args.output.absolute()
    require_no_links(output)
    require_no_links(args.key)
    if output == root or root in output.parents or output in root.parents:
        raise ValueError('Use a store workspace outside the source tree')
    directory, previous = prepare_generation(output, generation, args.sequence)
    bundle = directory / 'bundle'
    entries, files = [], []
    for package, manifest, archive in inputs:
        name = safe_name(manifest['artifactName'] + '-' + manifest['packageVersion'] + '.zip')
        if '/' in name:
            raise ValueError('Invalid artifact basename')
        target = bundle / name
        size, archive_hash = copy_store_artifact(archive, target, package['artifact'], frozen)
        if archive_hash != package['artifact']['sha256'] or size != package['artifact']['sizeBytes']:
            raise ValueError('Package changed during store assembly')
        files.append(dict(path=name, sizeBytes=size, sha256=archive_hash))
        entry = {key: manifest[key] for key in ('extensionId', 'artifactName', 'packageVersion', 'kind', 'minHostVersion', 'sdkVersion')}
        entry.update(artifact=dict(url=artifacts + manifest['artifactName'] + '/' + name,
            sizeBytes=size, sha256=archive_hash), manifestSha256=package['manifestSha256'])
        if manifest.get('metadata') is not None:
            entry['metadata'] = released.get(manifest['extensionId'], manifest['metadata'])
        entries.append(entry)
    catalog = bundle / 'catalog.json'
    write_json(catalog, dict(format='nexus.store.catalog', version=1, generationId=generation, sequence=args.sequence,
        channel=channel, publishedAt=args.published_at, entries=sorted(entries, key=lambda item: item['extensionId'])))
    signed = sign_metadata(root, args, catalog)
    write_json(bundle / 'catalog.sig.json', dict(format='nexus.detached.signature', version=1, keyId=args.key_id,
        algorithm='ecdsa-p256-sha256', encoding='base64-p1363', signature=signed['signature']))
    prefix = metadata + channel + '/generations/' + generation + '/'
    pointer = dict(format='nexus.store.pointer', version=1, generationId=generation, sequence=args.sequence, channel=channel,
        catalogUrl=prefix + 'catalog.json', catalogSha256=hash_file(catalog), signatureUrl=prefix + 'catalog.sig.json')
    write_json(bundle / 'index.json', pointer)
    if source is not None and source_files(root, contents=None) != source:
        raise ValueError('Metadata producer source changed')
    files.extend(dict(path=path.name, sizeBytes=path.stat().st_size, sha256=hash_file(path))
                 for path in (catalog, bundle / 'catalog.sig.json', bundle / 'index.json'))
    files.sort(key=lambda row: row["path"])
    publish_generation(output, directory, dict(status='PASS_LOCAL_SIGNED_STORE', profile=args.profile, keyId=args.key_id,
        bundledExtensions=[manifest['extensionId'] for package, manifest, _ in inputs if package['bundledByDefault']],
        publicKey=signed['publicKey'], packageSet=str(args.package_set), packageSetSha256=hash_file(args.package_set),
        producerSourceSha256=producer_sha256 or digest(json.dumps(source, sort_keys=True).encode()), files=files, pointer=pointer,
        scope='Local signed metadata and original packages; no upload or production release qualification.'), previous,
        verify_bytes=not frozen)
    return dict(status='PASS_LOCAL_SIGNED_STORE', receipt=str(output / 'store-receipt.json'), bundle=str(bundle))


def copy_store_artifact(archive, target, expected, frozen):
    if frozen and os.environ.get('PROJECT_SANDBOX_PYTHON'):
        try:
            os.link(archive, target)
        except OSError:
            pass
        else:
            return target.stat().st_size, expected['sha256']
    checksum = hashlib.sha256()
    size = 0
    with target.open('xb') as destination, archive.open('rb') as original:
        while block := original.read(1024 * 1024):
            checksum.update(block)
            size += destination.write(block)
    return size, checksum.hexdigest()


def sign_metadata(root, args, catalog):
    result = subprocess.run([str(args.node), "--input-type=module", "--eval", SIGN_METADATA, "--", str(args.key), str(catalog)],
        capture_output=True, encoding='utf-8', timeout=30)
    if result.returncode:
        raise ValueError('Store metadata signing failed: ' + result.stderr.strip())
    signed = json.loads(result.stdout)
    if args.profile == 'test' and args.key_id == 'fixture-only' and signed['publicKey'] != FIXTURE_PUBLIC:
        raise ValueError('Local fixture catalog public key differs from the test Host trust')
    if args.profile == 'production' and (signed['publicKey'] == FIXTURE_PUBLIC or
            any(word in args.key_id.lower() for word in ('test', 'fixture'))):
        raise ValueError('Fixture signing keys cannot produce production metadata')
    if args.profile == 'production':
        trust = json.loads((root / 'src/platform/Security/release-trust.json').read_bytes())
        if (trust.get('state') != 'configured' or trust.get('keys', {}).get(args.key_id) != signed['publicKey'] or
                trust.get('storeRoot') != args.metadata_root or
                not any(args.artifact_root.startswith(value) for value in trust.get('artifactRoots', [])) or
                args.sequence < trust.get('storeStableFloor', 1)):
            raise ValueError('Signing identity, roots or sequence differ from the production Host trust')
    return signed


def catalog_main(argv):
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ('package-set', 'output', 'key', 'node'):
        parser.add_argument('--' + name, type=Path, required=True)
    for name in ('key-id', 'metadata-root', 'artifact-root', 'generation', 'published-at'):
        parser.add_argument('--' + name, required=True)
    parser.add_argument('--sequence', type=int, required=True)
    parser.add_argument('--profile', choices=('test', 'production'), required=True)
    parser.add_argument('--channel', choices=('stable', 'develop'), default='stable')
    parser.add_argument('--distribution-catalog', type=Path)
    print(json.dumps(create_catalog(parser.parse_args(argv)), indent=2))


def bundle_path(directory, record):
    relative = record.get('bundleRelativePath', 'bundle')
    safe_name(relative)
    bundle = directory / relative
    require_no_links(bundle)
    if directory not in bundle.parents or not bundle.is_dir():
        raise ValueError('Store bundle is outside its owned workspace')
    return bundle


def verify_store(directory, record, *, verify_bytes):
    if record.get('status') != 'PASS_LOCAL_SIGNED_STORE':
        raise ValueError('Incomplete store workspace')
    bundle = bundle_path(directory, record)
    expected = record['files']
    if any('/' in safe_name(item['path']) for item in expected):
        raise ValueError('Store files must be direct children')
    if len({item['path'].casefold() for item in expected}) != len(expected):
        raise ValueError('Repeated store file identity')
    if {path.name for path in bundle.iterdir()} != {item['path'] for item in expected}:
        raise ValueError('Store bundle has unowned files')
    for item in expected:
        path = bundle / item['path']
        require_no_links(path)
        if (not path.is_file() or path.stat().st_size != item['sizeBytes'] or
                verify_bytes and hash_file(path) != item['sha256']):
            raise ValueError('Store bundle changed')
    return bundle


def prepare_generation(output, generation, sequence):
    require_no_links(output)
    previous = None
    if output.exists():
        if not (output / 'store-receipt.json').is_file() or any(
                item.name not in ('bundle', 'store-receipt.json', 'generations') for item in output.iterdir()):
            raise ValueError('Existing store workspace is not owned')
        previous = (output / 'store-receipt.json').read_bytes()
        record = json.loads(previous)
        verify_store(output, record, verify_bytes=True)
        if sequence <= record['pointer']['sequence'] or generation == record['pointer']['generationId']:
            raise ValueError('New store generation requires a higher sequence and distinct identity')
        history = output / 'generations' / record['pointer']['generationId']
        require_no_links(history)
        history.mkdir(parents=True, exist_ok=True)
        receipt = history / 'store-receipt.json'
        if receipt.exists() and receipt.read_bytes() != previous:
            raise ValueError('Historical store receipt changed')
        if not receipt.exists():
            receipt.write_bytes(previous)
    else:
        output.mkdir(parents=True)
    directory = output / 'generations' / generation
    require_no_links(directory)
    directory.mkdir(parents=True)
    (directory / 'bundle').mkdir()
    return directory, previous


def publish_generation(output, directory, record, previous, *, verify_bytes):
    receipt = output / 'store-receipt.json'
    if (receipt.read_bytes() if receipt.exists() else None) != previous:
        raise ValueError('Store pointer changed during generation')
    if previous is not None:
        verify_store(output, json.loads(previous), verify_bytes=True)
    record['bundleRelativePath'] = (directory / 'bundle').relative_to(output).as_posix()
    verify_store(output, record, verify_bytes=verify_bytes)
    write_json(directory / 'store-receipt.json', record)
    pending = output / 'store-receipt.pending.json'
    require_no_links(pending)
    if pending.exists():
        raise ValueError('Unowned pending store pointer')
    write_json(pending, record)
    pending.replace(receipt)


if __name__ == "__main__":
    main()
