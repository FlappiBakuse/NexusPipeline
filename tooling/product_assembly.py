"""Merge verified Host and maintenance publications into the application layout."""
import hashlib
import ast
from base64 import b64decode
from datetime import datetime, timezone
from time import time_ns
from types import SimpleNamespace
from uuid import uuid4
import json
import os
import re
import shutil
from desktop_bundle import require_no_links, safe_name
from pathlib import Path
from product_publish import desktop_execution_level, inventory
from source_snapshot import digest, external_directory, hash_file, manifest_records, ordinary_path, tree_files, write_json
from release_build import verify_store


def assemble_product(workspace, output, bundle_root, replace_application):
    workspace = ordinary_path(workspace).resolve()
    output = external_directory(Path(__file__).resolve().parent.parent, output)
    if workspace == output or workspace in output.parents or output in workspace.parents:
        raise ValueError('Assembly and publication workspaces must be disjoint')
    pointer = json.loads((workspace / 'publish-current.json').read_bytes())
    receipt = Path(pointer['receipt'])
    require_no_links(receipt)
    if workspace not in receipt.parents or hash_file(receipt) != pointer['sha256']:
        raise ValueError('Publication receipt is not bound to this workspace')
    published = json.loads(receipt.read_bytes())
    if published['status'] != 'PASS_PUBLISHED_NOT_ASSEMBLED':
        raise ValueError('Publication did not complete')
    execution_level = desktop_execution_level(published['profile'], published['acceptance'])
    if published['executionLevel'] != execution_level:
        raise ValueError('Publication execution level differs from its profile and purpose')
    sources, verified = collect_inputs(workspace, published)
    initial, initial_receipt = collect_initial(bundle_root, published['profile']) if bundle_root is not None else ({}, None)
    expected = [verified[name] for name in sorted(verified)]
    ownership = output / 'assembly.json'
    previous = []
    if output.exists() and any(output.iterdir()):
        if not ownership.is_file():
            raise ValueError('Existing assembly has no matching ownership receipt')
        saved = json.loads(ordinary_path(ownership).read_bytes())
        previous = saved['files']
        if (saved['format'], saved['version'], saved['publicationWorkspace']) != ('nexus.product.assembly', 1, str(workspace)):
            raise ValueError('Existing application has changed or unowned files')
        if owned_inventory(output, previous) != previous:
            raise ValueError('Existing application has changed or unowned files')
        if previous != expected and not replace_application:
            raise ValueError('Preserve existing acceptance data before replacing the application')
    output.mkdir(parents=True, exist_ok=True)
    record = dict(format='nexus.product.assembly', version=1, status='ASSEMBLY_INCOMPLETE',
                  profile=published['profile'], acceptance=published['acceptance'], executionLevel=execution_level,
                  source=published['source'], publicationWorkspace=str(workspace), publishReceipt=pointer,
                  initialExtensions=initial_receipt, toolSha256=hash_file(Path(__file__)))
    try:
        copy_application(output, sources, expected, previous)
        if not (output / 'runtime/instance.json').exists():
            copy_initial(output, initial)
    except BaseException:
        known = {tuple(sorted(row.items())) for row in expected + previous}
        record['files'] = [row for row in owned_inventory(output, expected + previous) if tuple(sorted(row.items())) in known]
        write_json(ownership, record)
        raise
    record.update(status='PASS_APPLICATION_ASSEMBLED', files=expected)
    write_json(ownership, record)
    return dict(status=record['status'], application=str(output), receipt=str(ownership))



def ordered_inventory(directory):
    return sorted(inventory(directory), key=lambda item: item['path'])


PUBLIC_ENTRIES = ('NexusPipeline.exe', 'NexusPipeline.update.exe', 'README.md', 'resources')


def owned_inventory(directory, records):
    for row in records:
        if safe_name(row['path']).split('/')[0] not in PUBLIC_ENTRIES:
            raise ValueError('Unknown public application ownership')
    files = []
    for name in PUBLIC_ENTRIES:
        path = ordinary_path(directory / name)
        if path.exists():
            if name == 'resources' and path.is_dir():
                files.extend(child for child, _ in tree_files(path, excluded=()))
            elif name != 'resources' and path.is_file():
                files.append(path)
            else:
                raise ValueError('Application entry changed shape')
    return [dict(path=path.relative_to(directory).as_posix(), sizeBytes=path.stat().st_size, sha256=hash_file(path))
            for path in sorted(files, key=lambda path: path.relative_to(directory).as_posix())]


def copy_application(application, sources, expected, previous):
    before = {item['path']: item for item in previous}
    after = {item['path']: item for item in expected}
    for item in expected:
        path = application / item['path']
        if path.exists() and item['path'] not in before:
            raise ValueError('New application destination already contains unowned bytes')
    for name, item in before.items():
        if after.get(name) != item:
            (application / name).unlink()
    def parents(names):
        return {'/'.join(name.split('/')[:index]) for name in names for index in range(1, len(name.split('/')))}
    for name in sorted(parents(before) - parents(after), key=lambda name: (name.count('/'), name), reverse=True):
        directory = application / name
        require_no_links(directory)
        directory.rmdir()
    for item in expected:
        destination = application / item['path']
        require_no_links(destination)
        destination.parent.mkdir(parents=True, exist_ok=True)
        if not destination.exists():
            copy_file(sources[item['path']], destination, item, immutable_slot=None)


def copy_file(source, target, expected, *, immutable_slot):
    require_no_links(source)
    require_no_links(target)
    if (immutable_slot is not None and os.environ.get('PROJECT_SANDBOX_PYTHON')
            and source.is_relative_to(immutable_slot) and target.is_relative_to(immutable_slot)):
        try:
            os.link(source, target)
        except OSError:
            pass
        else:
            if target.stat().st_size != expected['sizeBytes']:
                target.unlink()
                raise ValueError('Immutable assembly input changed: ' + str(source))
            return
    checksum = hashlib.sha256()
    size = 0
    with source.open('rb') as incoming, target.open('xb') as outgoing:
        while block := incoming.read(1024 * 1024):
            checksum.update(block)
            size += outgoing.write(block)
    if size != expected['sizeBytes'] or checksum.hexdigest() != expected['sha256']:
        target.unlink()
        raise ValueError('Assembly input changed while copying: ' + str(source))


def copy_initial(application, inputs):
    for name, value in inputs.items():
        destination = application / name
        require_no_links(destination)
        content = value if isinstance(value, bytes) else value.read_bytes()
        if destination.exists() and (not destination.is_file() or destination.read_bytes() != content):
            raise ValueError('Initial extension destination contains unowned bytes')
        destination.parent.mkdir(parents=True, exist_ok=True)
        if not destination.exists():
            destination.write_bytes(content)


def collect_inputs(workspace, published):
    sources, files = {}, {}

    def add(name, path, row):
        if name in sources:
            raise ValueError('Desktop runtime conflicts with a published product entry')
        sources[safe_name(name)] = path
        files[name] = dict(path=name, sizeBytes=row['sizeBytes'], sha256=row['sha256'])

    entries = {'Host': 'NexusPipeline.exe', 'Maintenance': 'NexusPipeline.update.exe',
               'Launcher': 'resources/desktop/NexusPipeline.Launcher.exe'}
    missing = entries.keys() - published['published'].keys()
    if missing:
        raise ValueError('Product entry is missing: ' + ', '.join(sorted(missing)))
    if published['published'].keys() - entries.keys():
        raise ValueError('Unknown product publication')
    for project, name in entries.items():
        directory = workspace / 'publish' / project.lower()
        expected = published['published'][project]
        actual = inventory(directory)
        filename = f'NexusPipeline.{project}.exe'
        if actual != expected or len(actual) != 1 or actual[0]['path'] != filename:
            raise ValueError('Published component changed or is missing its single-file entry')
        add(name, directory / filename, actual[0])
    desktop = workspace / 'desktop'
    receipt = ordinary_path(desktop / 'desktop-bundle.json')
    if hash_file(receipt) != published['desktopReceiptSha256']:
        raise ValueError('Desktop ownership receipt changed')
    bundle = json.loads(receipt.read_bytes())
    expected = [{key: row[key] for key in ('path', 'sizeBytes', 'sha256')} for row in bundle['files']]
    actual = ordered_inventory(desktop)
    actual = [row for row in actual if row['path'] != receipt.name]
    if bundle['status'] != 'PASS' or sorted(expected, key=lambda row: row['path']) != actual:
        raise ValueError('Desktop publication changed')
    for row in actual:
        add('resources/desktop/' + row['path'], desktop / row['path'], row)
    if 'resources/desktop/NexusPipeline.Desktop.exe' not in sources:
        raise ValueError('Desktop executable is missing')
    source = published['source']
    row = next(row for row in manifest_records(source) if row['path'] == 'tooling/application-readme.md')
    readme = ordinary_path(Path(source['exportRoot']) / row['path'])
    if readme.stat().st_size != row['sizeBytes'] or hash_file(readme) != row['sha256']:
        raise ValueError('Application README differs from its bound source')
    add('README.md', readme, row)
    manifest = published['applicationManifest']
    path = ordinary_path(manifest['path'])
    if workspace not in path.parents or hash_file(path) != manifest['sha256']:
        raise ValueError('Application manifest differs from its bound publication')
    add('resources/payload-manifest.json', path, dict(manifest, sizeBytes=path.stat().st_size))
    return sources, files


PREFIX = 'package-info/initial-extensions/'


def valid_name(name):
    return name.startswith(PREFIX) and '/' not in name[len(PREFIX):] and bool(re.fullmatch(
        r'(?:selection\.json|index\.json|catalog\.json|catalog\.sig\.json|[A-Za-z][A-Za-z0-9]*-[0-9]+\.[0-9]+\.[0-9]+(?:-(?:beta|rc)\.[1-9][0-9]*)?\.zip)',
        name[len(PREFIX):]))


def records(inputs):
    return [dict(path=name, sizeBytes=len(value) if isinstance(value, bytes) else value.stat().st_size,
                 sha256=hashlib.sha256(value).hexdigest() if isinstance(value, bytes) else hash_file(value))
            for name, value in sorted(inputs.items())]


def collect_initial(directory, profile):
    directory = Path(directory).absolute()
    require_no_links(directory)
    receipt = directory / 'store-receipt.json'
    stored = json.loads(receipt.read_bytes())
    if stored.get('status') != 'PASS_LOCAL_SIGNED_STORE' or stored['profile'] != profile:
        raise ValueError('Initial catalog profile does not match the product')
    bundle = verify_store(directory, stored, verify_bytes=True)
    catalog = json.loads((bundle / 'catalog.json').read_bytes())
    if catalog['channel'] != 'stable' or hash_file(bundle / 'catalog.json') != stored['pointer']['catalogSha256']:
        raise ValueError('Signed initial catalog changed')
    ids = stored['bundledExtensions']
    if not ids:
        return {}, None
    selected = [item for item in catalog['entries'] if item['extensionId'] in ids]
    if len(set(ids)) != len(ids) or len(selected) != len(ids) or not 1 <= len(ids) <= 64:
        raise ValueError('Initial extensions are incomplete')
    names = ['index.json', 'catalog.json', 'catalog.sig.json']
    names.extend(item['artifactName'] + '-' + item['packageVersion'] + '.zip' for item in selected)
    if not set(names) <= {item['path'] for item in stored['files']}:
        raise ValueError('Initial extension package missing')
    inputs = {PREFIX + name: bundle / name for name in names}
    inputs[PREFIX + 'selection.json'] = (json.dumps(dict(format='nexus.extensions.initial-selection',
        version=1, extensionIds=sorted(ids)), indent=2) + '\n').encode('utf-8')
    return inputs, dict(path=str(receipt), sha256=hash_file(receipt), files=records(inputs))


def from_assembly(assembly):
    bound = assembly.get('initialExtensions')
    if bound is None:
        return {}
    path = Path(bound['path'])
    if hash_file(path) != bound['sha256']:
        raise ValueError('Initial store receipt changed')
    inputs, actual = collect_initial(path.parent, assembly['profile'])
    if actual != bound:
        raise ValueError('Initial distribution inputs changed')
    return inputs


def fixture_key(host):
    source = (host / "tests/fixtures/StorageSeed/UpdateSourceSeed.cs").read_text(encoding="utf-8")
    literal = source.split("const string FixtureKey = ", 1)[1].split(";", 1)[0].strip()
    encoded = ast.literal_eval(literal)
    return b64decode(encoded, validate=True)


def next_sequence(root):
    from orchestrate_build import atomic_json, document
    ledger = root / "store-sequence.json"
    last = document(ledger)["sequence"] if ledger.exists() else 0
    sequence = max(last + 1, time_ns() // 1_000_000)
    atomic_json(ledger, dict(version=1, sequence=sequence))
    return sequence


def sign_store(log, host, root, package_set, channel, sequence, producer_sha256, packages):
    from orchestrate_build import document
    from release_build import create_catalog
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


def package_identities(rows, identity):
    result = {row["extensionId"]: identity(row) for row in rows}
    if len(result) != len(rows):
        raise ValueError("Repeated extension in package identities")
    return result


def catalog_identities(rows):
    return package_identities(rows, lambda row: [row["packageVersion"], row["artifact"]["sha256"], row["manifestSha256"]])


def assemble(log, host, candidate, publication, package_set, packages, frontends, sdk, stable, develop):
    from orchestrate_build import document, invoke, python
    app = candidate / "release-payload"
    bundle = ("--bundle-root", Path(stable["receipt"]).parent) if stable else ()
    invoke(log, host, python(host, "tooling/nexus.py", "product-assemble", "--publication-root", publication,
                            "--output", app, *bundle), signing_key=None)
    receipt = app / "assembly.json"
    record = document(receipt)
    if record["status"] != "PASS_APPLICATION_ASSEMBLED" or not record["acceptance"]:
        raise ValueError("Complete acceptance application is missing")
    initial = record["initialExtensions"]
    paths = [receipt, *[app / row["path"] for row in record["files"]]]
    if initial:
        for row in initial["files"]:
            path = app / row["path"]
            if path.stat().st_size != row["sizeBytes"] or hash_file(path) != row["sha256"]:
                raise ValueError("Assembled initial extension differs from its receipt")
            paths.append(path)
    if bool(initial) != bool(stable):
        raise ValueError("Initial extension receipt differs from the selected bundle")
    stores = {}
    for channel, store in (("stable", stable), ("develop", develop)):
        if store is None:
            continue
        bundle = candidate / "stores" / channel
        bundle.mkdir(parents=True)
        store_receipt = document(Path(store["receipt"]))
        verify_store(Path(store["receipt"]).parent, store_receipt, verify_bytes=True)
        for row in store_receipt["files"]:
            target = bundle / row["path"]
            copy_file(Path(store["bundle"]) / row["path"], target, row, immutable_slot=candidate.parents[1])
            paths.append(target)
        stores[channel] = dict(bundle=str(bundle))
    identities = package_identities([dict(package, extensionId=manifest["extensionId"], packageVersion=manifest["packageVersion"])
                                     for package, manifest, _ in packages],
                                    lambda row: [row["packageVersion"], row["artifact"]["sha256"], row["manifestSha256"]])
    catalog = document(candidate / "stores/develop/catalog.json")
    if catalog_identities(catalog["entries"]) != identities:
        raise ValueError("Develop store differs from the candidate packages")
    if initial:
        selected = {manifest["extensionId"] for package, manifest, _ in packages if package["bundledByDefault"]}
        selection = document(app / (PREFIX + "selection.json"))["extensionIds"]
        catalog = document(candidate / "stores/stable/catalog.json")
        if selection != sorted(selected) or catalog_identities(catalog["entries"]) != {name: identities[name] for name in selected}:
            raise ValueError("Initial bundle differs from the selected candidate packages")
    wrapper = candidate / "plugins.json"
    write_json(wrapper, dict(store=stores["develop"], initialStore=stores.get("stable"), sdk=sdk["receipt"],
                             packageCount=len(packages), packages=document(package_set)["runs"]))
    paths.append(wrapper)
    return dict(status=record["status"], receipt=str(receipt), candidateRoot=str(candidate), packageCount=len(packages),
                packageIdentities=identities, frontendCount=len(frontends)), paths


def frozen_declarations(source):
    def read(row):
        path = ordinary_path(Path(source["exportRoot"]) / row["path"])
        raw = path.read_bytes()
        if len(raw) != row["sizeBytes"] or digest(raw) != row["sha256"]:
            raise ValueError("Plugin declaration differs from frozen source: " + row["path"])
        return json.loads(raw)

    rows = {row["path"]: row for row in manifest_records(source)}
    bundled = read(rows["tooling/build-policy.json"])["bundledExtensions"]
    manifests = [read(row) for path, row in rows.items()
                 if re.fullmatch(r"plugins/(managed|specialized)/[^/]+/extension\.json", path)]
    declarations = package_identities(manifests, lambda row: (row["extensionId"] in bundled, bool(row.get("frontend"))))
    if len(set(bundled)) != len(bundled) or set(bundled) - declarations.keys():
        raise ValueError("Bundled plugin selection is invalid")
    return declarations


def finish_acceptance(log, run, host, slot_root, publication, compiled, sdk, batch):
    from orchestrate_build import document, file_record
    from release_build import package_inputs
    if (batch.get("format"), batch.get("version"), batch.get("status")) != ("nexus.plugins.batch", 1, "PASS"):
        raise ValueError("Plugin batch receipt did not qualify")
    package_set = run.run / "package-set.json"
    entries = [dict(label=row["extensionId"] + "-package", receipt=row["receipt"], sha256=hash_file(Path(row["receipt"])))
               for row in batch["packages"]]
    write_json(package_set, dict(status="PASS", sdkReceiptSha256=batch["sdkReceiptSha256"], runs=entries))
    producer_hash = digest(json.dumps(document(Path(compiled["source"]["sourceManifestPath"]))["files"], sort_keys=True).encode())
    packages = package_inputs(package_set)
    declarations = frozen_declarations(batch["source"])
    packaged = {manifest["extensionId"]: (package["bundledByDefault"], "frontend" in manifest)
                for package, manifest, _ in packages}
    if packaged != declarations or len(packaged) != len(packages):
        raise ValueError("Plugin packages differ from the frozen source declarations")
    frontends = sorted(name for name, (_, frontend) in declarations.items() if frontend)
    if frontends:
        frontend_receipt = Path(batch["nodes"]["frontend"]["result"]["receipt"])
        if sorted(document(frontend_receipt)["selectedExtensions"]) != frontends:
            raise ValueError("Built frontends differ from the frozen source declarations")
    stores = {}
    for channel in ("develop", "stable"):
        if channel == "stable" and not any(bundled for bundled, _ in declarations.values()):
            continue
        sequence = next_sequence(slot_root)
        stores[channel], _ = sign_store(run.run / ("store-" + channel + ".log"), host,
            run.slot / "stores" / str(sequence), package_set, channel, sequence, producer_hash, packages)
    result, paths = assemble(log, host, run.slot / "candidates" / run.run.name, publication,
        package_set, packages, frontends, sdk, stores.get("stable"), stores["develop"])
    run.nodes["application"]["files"] = [file_record(path) for path in paths]
    return result
