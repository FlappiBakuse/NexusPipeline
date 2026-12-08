"""Publish the Host and Windows lifecycle executables with their pinned desktop shell."""
import hashlib
import json
from pathlib import Path
import re
import subprocess
from uuid import uuid4
import xml.etree.ElementTree as ET
from artifact_lock import artifact_lock
from source_snapshot import hash_file, read_build_binaries
from build_product import build_environment, build_product, capture_build
from desktop_bundle import bundle_desktop, require_no_links
from build_product import resolve_sdk, sdk_environment, sdk_key
from git_source import git_identity
from build_product import lock_arguments
from source_snapshot import external_directory, manifest_records, ordinary_path, source_files, verify_export, write_json
from web_build import artifact_records
import struct


PROJECTS = ("Host", "Launcher", "Maintenance", "Installer", "Uninstaller")
BINDINGS = {"Maintenance": ("NexusHostSha256", "Host"), "Uninstaller": ("NexusInstallerSha256", "Installer")}


def inventory(root):
    result = []
    for path in sorted(root.rglob('*')):
        require_no_links(path)
        if path.is_file():
            result.append(dict(path=path.relative_to(root).as_posix(), sizeBytes=path.stat().st_size, sha256=hash_file(path)))
    return result


def clear_publish_slot(directory, receipt, actual):
    previous = json.loads(receipt.read_bytes()) if receipt.is_file() else []
    if actual != previous:
        raise ValueError('Publish slot contains changed or unowned files')
    try:
        for record in previous:
            (directory / record['path']).unlink()
    finally:
        write_json(receipt, inventory(directory))


def desktop_execution_level(profile, acceptance):
    if profile not in ('test', 'production') or type(acceptance) is not bool:
        raise ValueError('Invalid product privilege configuration')
    if acceptance and profile != 'test':
        raise ValueError('Acceptance requires the test profile')
    return 'requireAdministrator' if profile == 'production' or acceptance else 'asInvoker'


def verify_compilation(root, build_root, path, profile, env):
    path = ordinary_path(path).resolve(strict=True)
    build = json.loads(path.read_bytes())
    if path != build_root / "runs" / build["runId"] / "build-receipt.json":
        raise ValueError("Product publication requires the original compile receipt")
    if build["status"] != "PASS" or build["exitCode"] or build["profile"] != profile:
        raise ValueError("Product compilation failed or uses a different profile")
    source, web = build["source"], build["web"]
    frozen = ordinary_path(source["exportRoot"]).resolve(strict=True)
    if frozen != build_root / "source" or Path(web["output"]) != build_root / "web-workspace/apps/web/dist":
        raise ValueError("Product compile inputs leave their owned slot")
    records = manifest_records(source)
    if source_files(root, contents=None) != records:
        raise ValueError("Product source changed after compilation")
    verify_export(frozen, records)
    commit = source["sourceCommit"]
    if profile == "production" and not commit:
        raise ValueError("Production publication requires a fixed Git compile receipt")
    if commit and any(source[key] != value for key, value in git_identity(root, commit, records).items()):
        raise ValueError("Compilation Git identity differs from the fixed source")
    context = build["componentInputs"]
    if not {"NexusPipeline." + name for name in PROJECTS} <= set(context["projectNames"]):
        raise ValueError("Compilation does not cover all product projects")
    if context["context"]["dotnet"] != resolve_sdk(frozen, env):
        raise ValueError("Publish SDK changed after compilation")
    if artifact_records(web["output"]) != web["artifacts"]:
        raise ValueError("Compiled Web artifacts changed")
    binaries = read_build_binaries(build)
    if binaries != capture_build(build_root):
        raise ValueError("Compiled binary inventory changed")
    return build, records, binaries


def publish_product(root, build_root, output, runtime_archive, profile, *, acceptance, build_receipt, jobs):
    if jobs < 1:
        raise ValueError('Publish jobs must be positive')
    execution_level = desktop_execution_level(profile, acceptance)
    build_root, output = external_directory(root, build_root), external_directory(root, output)
    if output == build_root or output in build_root.parents or build_root in output.parents:
        raise ValueError('Product and compile slots must be disjoint')
    with artifact_lock(output):
        return publish_workspace(root, build_root, output, runtime_archive, profile, acceptance,
                                 build_receipt, jobs, execution_level)


def publish_workspace(root, build_root, output, runtime_archive, profile, acceptance,
                      build_receipt, jobs, execution_level):
    ownership = output / 'product-workspace.json'
    expected_owner = dict(format='nexus.product.workspace', version=1, buildRoot=str(build_root), profile=profile)
    if output.exists() and any(output.iterdir()):
        if not ownership.is_file() or json.loads(ownership.read_bytes()) != expected_owner:
            raise ValueError('Existing product workspace is not owned by this build')
    output.mkdir(parents=True, exist_ok=True)
    write_json(ownership, expected_owner)
    if build_receipt is None:
        if profile == 'production':
            raise ValueError('Production publication requires --build-receipt')
        result = build_product(root, build_root, profile, ['NexusPipeline.' + name for name in PROJECTS], source=None, runtime_identifier=None, jobs=jobs)
        if result:
            raise ValueError('Product compile failed; original build reports retained')
        current = json.loads((build_root / 'build-receipt.json').read_bytes())
        build_receipt = build_root / 'runs' / current['runId'] / 'build-receipt.json'
    env = build_environment(build_root)
    build, _, binaries = verify_compilation(root, build_root, build_receipt, profile, env)
    source = build['source']
    frozen = Path(source['exportRoot'])
    run = output / 'runs' / uuid4().hex
    run.mkdir(parents=True)
    sdk = build['componentInputs']['context']['dotnet']
    report = dict(status='RUNNING', profile=profile, acceptance=acceptance, executionLevel=execution_level,
                  source=source, dotnet=sdk,
                  buildReceipt=str(build_root / 'runs' / build['runId'] / 'build-receipt.json'), commands=[])
    write_json(run / 'publish-receipt.json', report)
    try:
        env = sdk_environment(env, sdk)
        # NuGet uses a shared lock directory for concurrent access to its package cache.
        env.setdefault('NUGET_SCRATCH', str(Path(env['NUGET_PACKAGES']).parent / 'nuget-scratch'))
        sdk_binary = shared_sdk(build_root, binaries)
        published = publish_components(build_root, output, profile, build, frozen, run, env, report, sdk_binary, jobs)
        worker = published.pop('Installer')[0]
        report['installerWorker'] = dict(path=str(output / 'publish/installer/NexusPipeline.Installer.exe'), file=worker)
        report['uninstallerEntry'] = dict(path=str(output / 'publish/uninstaller/NexusPipeline.Uninstaller.exe'),
                                         file=published.pop('Uninstaller')[0], workerSha256=worker['sha256'])
        desktop = output / 'desktop'
        desktop_result = bundle_desktop(frozen, Path(runtime_archive), desktop)
        report['desktop'] = desktop_result
        report['desktopReceiptSha256'] = hash_file(desktop / 'desktop-bundle.json')
        report['published'] = published
        frontend = next(item for item in build['web']['artifacts'] if item['path'] == 'index.html')
        manifest = create_manifest(frozen, source, profile, published,
            json.loads((desktop / 'desktop-bundle.json').read_bytes()), frontend['sha256'])
        write_json(run / 'payload-manifest.json', manifest)
        report['applicationManifest'] = dict(path=str(run / 'payload-manifest.json'), sha256=hash_file(run / 'payload-manifest.json'))
        report['status'] = 'PASS_PUBLISHED_NOT_ASSEMBLED'
        write_json(run / 'publish-receipt.json', report)
        write_json(output / 'publish-current.json', dict(receipt=str(run / 'publish-receipt.json'), sha256=hash_file(run / 'publish-receipt.json')))
        return dict(status=report['status'], receipt=str(run / 'publish-receipt.json'))
    except Exception as error:
        report.update(status='FAIL', error=str(error))
        write_json(run / 'publish-receipt.json', report)
        raise


def publish_components(build_root, output, profile, build, frozen, run, env, report, sdk, jobs, projects=PROJECTS):
    from concurrent.futures import ThreadPoolExecutor
    published = {}

    def publish(project):
        binding = BINDINGS.get(project)
        image_hash = published[binding[1]][0]["sha256"] if binding else None
        return publish_component(build_root, output, profile, build, frozen, run, env,
                                 report["executionLevel"], sdk, project, binding, image_hash, jobs)

    failures, evidence = {}, {}
    with ThreadPoolExecutor(max_workers=jobs) as pool:
        for group in ([name for name in projects if name not in BINDINGS], [name for name in projects if name in BINDINGS]):
            futures = {}
            for name in group:
                dependency = BINDINGS[name][1] if name in BINDINGS else None
                if dependency in failures:
                    evidence[name] = dict(project=name, status="BLOCKED", blockedBy=dependency)
                else:
                    futures[name] = pool.submit(publish, name)
            for name, future in futures.items():
                try:
                    published[name], evidence[name] = future.result()
                except (OSError, ValueError, subprocess.SubprocessError) as error:
                    failures[name] = error
                    evidence[name] = dict(project=name, status="FAILED", error=str(error))
    report["commands"] = [evidence[name] for name in projects]
    if failures:
        raise next(iter(failures.values()))
    return published


def publish_component(build_root, output, profile, build, frozen, run, env, level, sdk_binary,
                      project, binding, image_hash, jobs):
    destination = output / "publish" / project.lower()
    slot_receipt = output / ("publish-" + project.lower() + "-files.json")
    sdk = sdk_binary if binding is None else None
    ready = profile == "production" and project in ("Host", "Launcher")
    execution_level = "asInvoker" if project in ("Installer", "Uninstaller") else level
    clear_publish_slot(destination, slot_receipt, inventory(destination))
    restore_args = lock_arguments(build["restoreLocks"])
    dotnet = build['componentInputs']['context']['dotnet']
    command = [dotnet['path'], 'publish', str(frozen / 'apps' / project.lower() / ('NexusPipeline.' + project + '.csproj')),
               '--configuration', 'Release', '--runtime', 'win-x64', '--self-contained', 'false', '--nologo',
               '--disable-build-servers', f'-m:{jobs}', '--output', str(destination),
               f'-p:NexusArtifactsRoot={output / "work" / project.lower()}',
               f'-p:NexusPackagesRoot={env["NUGET_PACKAGES"]}',
               f'-p:NexusSdkKey={sdk_key(dotnet)}',
               f'-p:NexusTestHost={str(profile == "test").lower()}',
               f'-p:NexusRequireAdministrator={str(execution_level == "requireAdministrator").lower()}',
               f'-p:NexusWebRoot={build_root / "web-workspace/apps/web/dist"}', '-p:RestoreLockedMode=true',
               '-p:IncludeNativeLibrariesForSelfExtract=true',
               '-p:IncludeAllContentForSelfExtract=false', '-p:EnableCompressionInSingleFile=false',
               '-p:CopyOutputSymbolsToPublishDirectory=false', '-p:PublishReferencesDocumentationFiles=false',
               '-p:DebugType=None', '-p:DebugSymbols=false', '-p:AllowedReferenceRelatedFileExtensions=.xml',
               '-p:PublishIISAssets=false',
               '-p:PublishTrimmed=false', f'-p:PublishReadyToRun={str(ready).lower()}', *restore_args]
    if sdk:
        command.append(f'-p:NexusSdkRuntime={sdk}')
    if binding:
        command.append(f'-p:{binding[0]}={image_hash}')
    temporary = run / (project.lower() + "-tmp")
    temporary.mkdir()
    log = run / (project.lower() + ".log")
    try:
        with log.open("wb") as stream:
            subprocess.run(command, cwd=frozen, env={**env, "TEMP": str(temporary), "TMP": str(temporary)},
                           stdout=stream, stderr=subprocess.STDOUT, check=True)
    finally:
        files = inventory(destination)
        write_json(slot_receipt, files)
    entry = destination / ("NexusPipeline." + project + ".exe")
    verify_publish(entry, project, sdk.read_bytes() if sdk else None)
    verify_execution_level(entry, execution_level)
    if pe_subsystem(entry) != (3 if project == "Installer" else 2):
        raise ValueError("Published executable subsystem differs from its role")
    if len(files) != 1 or files[0]["path"] != entry.name:
        raise ValueError("Single-file publication contains additional files")
    return files, dict(project=project, command=command, log=str(log), exitCode=0)


def shared_sdk(build_root, binary_manifest):
    relative = "NexusPipeline.Extensibility/release/NexusPipeline.Extensibility.dll"
    path = build_root / "build/bin" / relative
    expected = next(item for item in binary_manifest if item["path"] == relative)
    if hash_file(path) != expected["sha256"]:
        raise ValueError("Compiled SDK changed")
    return path


def prepare_bundles(source, build_root, run_root, methods):
    required = {
        'NexusPipeline.StorageTests.MaintenanceBinaryTests.' + name for name in (
            'RestoresFailedCandidate', 'RestoresDerivedPayload', 'CommitsPreparedCandidate', 'RejectsUnconfirmedParentStop',
            'ConsumesStartupUpdate', 'ConsumesDeferredStartup', 'RestartsOwnedDesktop', 'RestoresInterruptedExchangeAtStartup')}
    if not any(required_method == selected or required_method.startswith(selected + '.')
               for required_method in required for selected in methods):
        return None
    output = build_root / 'test-publication'
    require_no_links(output)
    marker = output / 'workspace.json'
    owner = dict(format='nexus.test.publication', version=1, buildRoot=str(build_root))
    if output.exists() and any(output.iterdir()) and (not marker.is_file() or json.loads(marker.read_bytes()) != owner):
        raise ValueError('Native bundle workspace has unknown ownership')
    write_json(marker, owner)
    build = json.loads((build_root / 'build-receipt.json').read_bytes())
    sdk = build['componentInputs']['context']['dotnet']
    env = sdk_environment(build_environment(build_root), sdk)
    report = dict(status='RUNNING', profile='test', executionLevel=desktop_execution_level('test', False),
                  source=build['source'], dotnet=sdk, commands=[])
    run = output / 'runs' / uuid4().hex
    run.mkdir(parents=True)
    sdk_binary = shared_sdk(build_root, read_build_binaries(build))
    try:
        published = publish_components(build_root, output, "test", build, source, run, env, report, sdk_binary, 2,
                                       projects=("Host", "Maintenance", "Launcher"))
        report.update(status='PASS', published=published)
    except Exception as error:
        report.update(status='FAIL', error=str(error))
        raise
    finally:
        write_json(run / 'publish-receipt.json', report)
    proof = dict(root=str(output / 'publish'), receipt=str(run / 'publish-receipt.json'),
                 receiptSha256=hash_file(run / 'publish-receipt.json'), files=inventory(output / 'publish'))
    write_json(run_root / 'maintenance-bundles.json', proof)
    return proof


def verify_bundles(proof):
    if proof is not None and (hash_file(Path(proof['receipt'])) != proof['receiptSha256'] or
                              inventory(Path(proof['root'])) != proof['files']):
        raise ValueError('Executable maintenance fixture inputs changed during the native method')


HOST = 'NexusPipeline.exe'
LAUNCHER = 'resources/desktop/NexusPipeline.Launcher.exe'
HELPER = 'NexusPipeline.update.exe'
ENTRY = 'resources/desktop/NexusPipeline.Desktop.exe'
ASAR = 'resources/desktop/resources/app.asar'
MANIFEST = 'resources/payload-manifest.json'


def canonical(value):
    return json.dumps(value, ensure_ascii=True, sort_keys=True, separators=(',', ':')).encode('utf-8')


def product_version(root, source_rows):
    name = 'Directory.Build.props'
    original = next(item for item in source_rows if item['path'] == name)
    data = (root / name).read_bytes()
    if hashlib.sha256(data).hexdigest() != original['sha256']:
        raise ValueError('Published version source changed')
    version = ET.fromstring(data).findtext('./PropertyGroup/Version')
    if not version:
        raise ValueError('Published version source is missing its Version')
    return version


def kind(name):
    fixed = {HOST: 'host', HELPER: 'update-entry', 'README.md': 'readme', ENTRY: 'desktop-entry', ASAR: 'desktop-app',
        'resources/desktop/LICENSE': 'license', 'resources/desktop/LICENSES.chromium.html': 'license',
        'resources/desktop/version': 'runtime-manifest'}
    if name in fixed:
        return fixed[name]
    if name.startswith('resources/desktop/'):
        return 'desktop-runtime'
    raise ValueError('Path outside the public application: ' + name)


def create_manifest(root, source, profile, published, desktop, frontend):
    if profile not in ('test', 'production'):
        raise ValueError('Known publication profile required')
    commit, tree = source['sourceCommit'], source['sourceTree']
    if (commit is None) != (tree is None) or any(value is not None and re.fullmatch('[a-f0-9]{40}', value) is None for value in (commit, tree)):
        raise ValueError('Application source identity is invalid')
    if profile == 'production' and (source['sourceMode'] != 'git-commit' or commit is None):
        raise ValueError('Production application publication requires its exact clean Git source')
    source_file = root / 'tooling/application-readme.md'
    raw = Path(source['sourceManifestPath']).read_bytes()
    if hashlib.sha256(raw).hexdigest() != source['sourceSnapshotHash']:
        raise ValueError('Application source manifest changed')
    source_rows = json.loads(raw)['files']
    version = product_version(root, source_rows)
    readme = next(item for item in source_rows if item['path'] == 'tooling/application-readme.md')
    if hashlib.sha256(source_file.read_bytes()).hexdigest() != readme['sha256']:
        raise ValueError('Application README changed from the frozen source')
    rows = []
    for project, name in (('Host', HOST), ('Launcher', LAUNCHER), ('Maintenance', HELPER)):
        records = published[project]
        if len(records) != 1 or records[0]['path'] != 'NexusPipeline.' + project + '.exe':
            raise ValueError('Only single-file product publications belong to the application')
        rows.append(dict(path=name, sizeBytes=records[0]['sizeBytes'], sha256=records[0]['sha256'], kind=kind(name)))
    rows.append(dict(path='README.md', sizeBytes=readme['sizeBytes'], sha256=readme['sha256'], kind='readme'))
    for item in desktop['files']:
        name = 'resources/desktop/' + item['path']
        rows.append(dict(path=name, sizeBytes=item['sizeBytes'], sha256=item['sha256'], kind=kind(name)))
    rows.sort(key=lambda item: item['path'])
    names = [item['path'] for item in rows] + [MANIFEST]
    required = {HOST, LAUNCHER, HELPER, 'README.md', ENTRY, ASAR, 'resources/desktop/locales/en-US.pak', 'resources/desktop/locales/zh-CN.pak'}
    if not required <= set(names) or any(item['sizeBytes'] <= 0 for item in rows if item['path'] in required):
        raise ValueError('Application public entries and selected locales are incomplete')
    directories = {''} | {'/'.join(name.split('/')[:index]) for name in names for index in range(1, len(name.split('/')))}
    if (len(rows) > 4095 or len({item['path'].casefold() for item in rows}) != len(rows) or
            len(names) + len(directories) > 4096 or
            sum(item['sizeBytes'] for item in rows) > 512 * 1024 * 1024 or
            any(not 0 <= item['sizeBytes'] <= 256 * 1024 * 1024 for item in rows)):
        raise ValueError('Application exceeds the public file or byte bound')
    if rows[0]['sha256'] == rows[1]['sha256']:
        raise ValueError('Host and update entry must be distinct programs')
    runtime = dict(desktop['runtimeIdentity'])
    # The final desktop closure also owns the GUI launcher. Keep the Electron archive/profile
    # identity intact and bind every final helper byte, without claiming it came from that archive.
    runtime_inventory = dict(schemaVersion=1, electronVersion=desktop['runtime']['version'],
        electronArchiveSha256=desktop['runtime']['sha256'], runtimeProfileId=runtime['runtimeProfileId'],
        runtimeProfileSha256=runtime['runtimeProfileSha256'],
        files=[dict(path=item['path'][18:], sizeBytes=item['sizeBytes'], sha256=item['sha256'])
               for item in rows if item['path'].startswith('resources/desktop/') and item['kind'] != 'desktop-app'])
    runtime['runtimeInventorySha256'] = hashlib.sha256(canonical(runtime_inventory)).hexdigest()
    desktop_identity = dict(entryPoint=ENTRY, appArchive=ASAR, electronVersion=desktop['runtime']['version'],
        electronArchiveSha256=desktop['runtime']['sha256'],
        packageLockSha256=hashlib.sha256((root / 'tooling/desktop-tools/package-lock.json').read_bytes()).hexdigest(),
        bootstrapProtocolVersion=1, **runtime)
    inputs = dict(sourceSnapshotHash=source['sourceSnapshotHash'], sourceSha=commit, sourceTreeSha=tree,
        hostVersion=version, sdkVersion='0.1.0', profile=profile, frontendHash=frontend, desktop=desktop_identity, files=rows)
    return dict(schemaVersion=1, product='NexusPipeline', productVersion=version, installationGeneration='v1', rid='win-x64',
        sourceSha=commit, sourceTreeSha=tree, buildId=hashlib.sha256(canonical(inputs)).hexdigest(), frontendHash=frontend,
        desktop=desktop_identity, files=rows)


MARKER = bytes.fromhex('8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae')
MAX_IMAGE = 2 * 1024 * 1024
MAX_FILE = 256 * 1024 * 1024


def require(condition, reason):
    if not condition:
        raise ValueError('Single-file bundle: ' + reason)


def take(stream, size):
    data = stream.read(size)
    require(len(data) == size, 'truncated input')
    return data


def read_string(stream, maximum):
    length = 0
    for shift in range(0, 35, 7):
        value = take(stream, 1)[0]
        length |= (value & 127) << shift
        if not value & 128:
            require(0 < length <= maximum, 'string bound')
            return take(stream, length).decode('utf-8', errors='strict')
    raise ValueError('Single-file bundle: invalid string length')


def image_extent(stream):
    stream.seek(0)
    header = take(stream, 64)
    require(header[:2] == b'MZ', 'DOS header')
    offset = struct.unpack_from('<I', header, 60)[0]
    require(64 <= offset <= MAX_IMAGE - 4096, 'PE header offset')
    stream.seek(offset)
    pe = take(stream, 24)
    machine, count, optional = struct.unpack_from('<HH12xH', pe, 4)
    require(pe[:4] == b'PE\0\0' and machine == 0x8664 and 0 < count <= 96 and 112 <= optional <= 4096, 'PE header')
    require(struct.unpack('<H', take(stream, 2))[0] == 0x20b, 'PE32+ required')
    stream.seek(offset + 24 + optional)
    end = offset + 24 + optional + count * 40
    for _ in range(count):
        section = take(stream, 40)
        size, position = struct.unpack_from('<II', section, 16)
        require(position <= MAX_IMAGE and size <= MAX_IMAGE - position, 'native section bound')
        end = max(end, position + size)
    require(end <= MAX_IMAGE, 'native image bound')
    return end


def read_bundle(stream):
    stream.seek(0, 2)
    length = stream.tell()
    require(64 < length <= MAX_FILE, 'executable bound')
    extent = image_extent(stream)
    stream.seek(0)
    image = take(stream, extent)
    marker = image.find(MARKER)
    require(marker >= 8 and image.find(MARKER, marker + 1) == -1, 'bundle marker')
    header = struct.unpack_from('<q', image, marker - 8)[0]
    require(extent <= header < length - 52, 'bundle header offset')
    stream.seek(header)
    major, minor, count = struct.unpack('<IIi', take(stream, 12))
    require((major, minor) == (6, 0) and 0 < count <= 512, 'bundle version/count')
    require(re.fullmatch(r'[A-Za-z0-9_-]{1,128}', read_string(stream, 128)), 'bundle ID')
    deps, deps_size, config, config_size, flags = struct.unpack('<qqqqQ', take(stream, 40))
    require(flags == 0, 'managed extraction mode')
    files, folded, ranges = {}, set(), []
    for _ in range(count):
        offset, size, compressed, kind = struct.unpack('<qqqB', take(stream, 25))
        name = read_string(stream, 240)
        require(not name.startswith('/') and not re.search(r'[\\:%?*"<>|\x00-\x1f]', name) and
                all(part not in ('', '.', '..') and not part.endswith(('.', ' ')) for part in name.split('/')) and
                all(not re.fullmatch(r'(?i)(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(?:\..*)?', part)
                    for part in name.split('/')), 'member path')
        require(name.casefold() not in folded and 0 <= kind <= 5 and compressed == 0 and
                extent <= offset <= header and 0 < size <= header - offset, 'member identity/range')
        folded.add(name.casefold())
        files[name] = {'offset': offset, 'sizeBytes': size, 'kind': kind}
        ranges.append((offset, offset + size))
    ranges.sort()
    require(all(left[1] <= right[0] for left, right in zip(ranges, ranges[1:])), 'overlapping members')
    for kind, location, size in ((3, deps, deps_size), (4, config, config_size)):
        values = [item for item in files.values() if item['kind'] == kind]
        require(len(values) == 1 and (values[0]['offset'], values[0]['sizeBytes']) == (location, size), 'configuration binding')
    return files


def read_member(stream, files, name, kind):
    value = files.get(name)
    require(value is not None and value['kind'] == kind, 'required member: ' + name)
    stream.seek(value['offset'])
    return take(stream, value['sizeBytes'])


def verify_publish(path, project, sdk):
    with path.open('rb') as stream:
        files = read_bundle(stream)
        main = read_member(stream, files, 'NexusPipeline.' + project + '.dll', 1)
        require(main[:2] == b'MZ', 'managed entry')
        if project in ('Maintenance', 'Uninstaller'):
            prefix = 'NexusPipeline.' + project
            require(set(files) == {prefix + suffix for suffix in ('.dll', '.deps.json', '.runtimeconfig.json')},
                    'standalone entry closure')
            if project == 'Maintenance':
                require(path.stat().st_size <= 512 * 1024, 'update window size limit')
        else:
            require(read_member(stream, files, 'NexusPipeline.Extensibility.dll', 1) == sdk, 'shared SDK producer bytes')
        config = json.loads(read_member(stream, files, 'NexusPipeline.' + project + '.runtimeconfig.json', 4))['runtimeOptions']
        frameworks = config.get('frameworks', [config['framework']] if 'framework' in config else [])
        expected = {'Microsoft.NETCore.App', 'Microsoft.AspNetCore.App'} if project == 'Host' else {'Microsoft.NETCore.App'}
        require('includedFrameworks' not in config and {item['name'] for item in frameworks} == expected and
                all(re.fullmatch(r'10\.\d+\.\d+', item['version']) for item in frameworks), 'framework-dependent runtime')
        require('System.Private.CoreLib.dll' not in files and 'coreclr.dll' not in files, 'embedded shared runtime')
        return {'bundleVersion': '6.0', 'memberCount': len(files), 'frameworks': frameworks}


def pe_subsystem(path):
    data = Path(path).read_bytes()
    if len(data) < 64 or data[:2] != b'MZ':
        raise ValueError('Not a Windows PE executable')
    offset = struct.unpack_from('<I', data, 60)[0]
    if offset + 94 > len(data) or data[offset:offset + 4] != b'PE\0\0':
        raise ValueError('Missing PE optional header')
    return struct.unpack_from('<H', data, offset + 24 + 68)[0]


def embedded_manifest(path):
    data = Path(path).read_bytes()
    if data[:2] != b"MZ":
        raise ValueError("Not a Windows PE executable")
    pe = struct.unpack_from("<I", data, 0x3C)[0]
    if data[pe:pe + 4] != b"PE\0\0":
        raise ValueError("Missing PE signature")
    sections, optional_size = struct.unpack_from("<H12xH", data, pe + 6)
    optional = pe + 24
    magic = struct.unpack_from("<H", data, optional)[0]
    directories = optional + (112 if magic == 0x20B else 96)
    resource_rva = struct.unpack_from("<I", data, directories + 16)[0]
    section_table = optional + optional_size

    def offset(rva):
        for number in range(sections):
            entry = section_table + 40 * number
            virtual_size, virtual_address, raw_size, raw_pointer = struct.unpack_from("<IIII", data, entry + 8)
            if virtual_address <= rva < virtual_address + max(virtual_size, raw_size):
                return raw_pointer + rva - virtual_address
        raise ValueError("Resource address does not belong to a PE section")

    base = offset(resource_rva)

    def entries(relative):
        position = base + relative
        named, indexed = struct.unpack_from("<HH", data, position + 12)
        return [struct.unpack_from("<II", data, position + 16 + 8 * index)
                for index in range(named + indexed)]

    candidates = [target for identifier, target in entries(0) if identifier == 24]
    if len(candidates) != 1:
        raise ValueError("Expected exactly one manifest resource type")
    target = candidates[0]
    while target & 0x80000000:
        children = entries(target & 0x7FFFFFFF)
        if len(children) != 1:
            raise ValueError("Expected one manifest identity/language")
        _, target = children[0]
    rva, size = struct.unpack_from("<II", data, base + target)
    return data[offset(rva):offset(rva) + size]


def verify_execution_level(path, expected):
    root = ET.fromstring(embedded_manifest(path))
    settings = [(element.get('level'), element.get('uiAccess')) for element in root.iter()
                if element.tag.endswith('requestedExecutionLevel')]
    if settings != [(expected, 'false')]:
        raise ValueError(f'{Path(path).name}: expected execution level {expected} and uiAccess=false, found {settings}')
