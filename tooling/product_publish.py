"""Publish a frozen Host and maintenance runtime with the pinned desktop shell."""
import hashlib
import json
import re
import subprocess
import time
import uuid
import xml.etree.ElementTree as ET
from artifact_lock import artifact_lock
from binary_inputs import hash_file, read_build_binaries
from build_inputs import project_inputs, solution_inputs, verified_source_files
from build_product import build_environment, build_product, capture_build
from concurrent.futures import FIRST_COMPLETED, ThreadPoolExecutor, wait
from datetime import datetime, timezone
from desktop_bundle import bundle_desktop, require_no_links
from dotnet_bundle import verify_publish
from dotnet_sdk import resolve_sdk, sdk_environment, sdk_key
from git_source import clean_commit, git_identity
from pathlib import Path
from sdk_locks import lock_arguments
from source_snapshot import digest, external_directory, ordinary_path, source_files, write_json
from verify_manifests import pe_subsystem, verify_execution_level
from web_build import reuse_web


PROJECTS = ('Host', 'Launcher', 'Maintenance', 'Installer', 'Uninstaller')
BINDINGS = {'Maintenance': ('NexusHostSha256', 'Host'), 'Uninstaller': ('NexusInstallerSha256', 'Installer')}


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
    raw = path.read_bytes()
    build = json.loads(raw)
    if path != build_root / 'runs' / build['runId'] / 'build-receipt.json':
        raise ValueError('Product publication requires the original compile receipt')
    if (build['profile'] != profile or build['status'] != 'PASS' or build['compileExitCode'] != 0 or
            build['exitCode'] != 0 or build['responsibilities']['lint']['status'] != 'PASS'):
        raise ValueError('Compilation profile or successful compile boundaries differ')
    source = build['source']
    manifest = ordinary_path(source['sourceManifestPath']).resolve(strict=True)
    frozen = ordinary_path(source['exportRoot']).resolve(strict=True)
    if frozen != build_root / 'source' or manifest != build_root / 'source-manifests' / (source['sourceSnapshotHash'] + '.json'):
        raise ValueError('Compilation source is outside its owned slot')
    data = manifest.read_bytes()
    if digest(data) != source['sourceSnapshotHash']:
        raise ValueError('Compiled source manifest changed')
    records = json.loads(data)['files']
    if source_files(root, contents=None) != records or source['fileCount'] != len(records):
        raise ValueError('Product source changed after compilation')
    commit = source['sourceCommit']
    if profile == 'production' and commit is None:
        raise ValueError('Production publication requires a fixed Git compile receipt')
    if commit is not None and any(source[key] != value for key, value in git_identity(root, commit, records).items()):
        raise ValueError('Compilation Git identity differs from the fixed source')
    verified = verified_source_files(frozen, records)
    sdk = resolve_sdk(frozen, env)
    context = build['componentInputs']
    selected = build['requestedProjects']
    actual = solution_inputs(frozen, profile, env, selected, records, sdk=sdk, verified_files=verified, runtime_identifier=None)
    web = build['web']
    work = build_root / 'web-workspace/apps/web/dist'
    web_keys = ('componentInputs', 'artifacts', 'output', 'originalReceiptSha256')
    live = reuse_web(build_root, web['componentInputs'])
    if (web['source'] != source or web['status'] != 'PASS' or Path(web['output']) != work or live is None or
            any(web[key] != live[key] for key in web_keys)):
        raise ValueError('Compiled Web artifacts changed')
    actual.update(webInputs=live['componentInputs']['sha256'], webArtifacts=live['artifacts'])
    names = ['NexusPipeline.' + name for name in PROJECTS]
    if context != actual or not set(names).issubset(actual['projectNames']):
        raise ValueError('Compilation does not cover the product project closure')
    current = project_inputs(frozen, profile, env, names, actual['webInputs'], actual['webArtifacts'],
                             records, sdk=sdk, verified_files=verified, runtime_identifier=None)
    if any(build['projectInputs'].get(name) != component for name, component in current.items()):
        raise ValueError('Product project input closure changed after compilation')
    lock_arguments(build['restoreLocks'])
    binaries = read_build_binaries(build)
    if binaries != capture_build(build_root):
        raise ValueError('Compiled binary inventory changed')
    return build, records, binaries


def publish_components(root, build_root, output, profile, build, source, frozen, run, env, report, sdk, jobs):
    pending = list(PROJECTS)
    active, published, evidence, failures = {}, {}, {}, {}
    with ThreadPoolExecutor(max_workers=jobs) as pool:
        while pending or active:
            for project in tuple(pending):
                binding = BINDINGS.get(project)
                if binding and binding[1] in failures:
                    failures[project] = ValueError('Blocked by ' + binding[1])
                    evidence[project] = dict(project=project, status='BLOCKED', blockedBy=binding[1])
                    pending.remove(project)
                    continue
                if len(active) == jobs or (binding and binding[1] not in published):
                    continue
                image = published[binding[1]][0]['sha256'] if binding else None
                future = pool.submit(publish_component, root, build_root, output, profile, build, source, frozen,
                                     run, env, report['executionLevel'], sdk, project, binding, image, jobs)
                active[future] = project
                pending.remove(project)
            if not active:
                break
            done, _ = wait(active, return_when=FIRST_COMPLETED)
            for future in done:
                project = active.pop(future)
                try:
                    published[project], evidence[project] = future.result()
                except Exception as error:
                    failures[project] = error
                    log = run / (project.lower() + '.log')
                    evidence[project] = dict(project=project, status='FAILED', error=str(error), log=str(log),
                                             exitCode=getattr(error, 'returncode', 1))
    report['commands'] = [evidence[project] for project in PROJECTS if project in evidence]
    if failures:
        raise next(iter(failures.values()))
    return {project: published[project] for project in PROJECTS}


def publish_product(root, build_root, output, runtime_archive, profile, *, acceptance, build_receipt, jobs):
    if jobs < 1:
        raise ValueError('Publish jobs must be positive')
    execution_level = desktop_execution_level(profile, acceptance)
    root = Path(root).resolve(strict=True)
    build_root, output = external_directory(root, build_root), external_directory(root, output)
    for path in (build_root, output):
        require_no_links(path)
        if path == root or root in path.parents or path in root.parents:
            raise ValueError('Product outputs must be outside the source tree')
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
    build, source_manifest, binaries = verify_compilation(root, build_root, build_receipt, profile, env)
    source = build['source']
    frozen = Path(source['exportRoot'])
    run = output / 'runs' / (datetime.now(timezone.utc).strftime('%Y%m%dT%H%M%S') + '-' + uuid.uuid4().hex[:8])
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
        published = publish_components(root, build_root, output, profile, build, source, frozen, run, env,
                                       report, sdk_binary, jobs)
        lock_arguments(build['restoreLocks'])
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
        index = Path(build['web']['output']) / 'index.html'
        if index.stat().st_size != frontend['sizeBytes'] or hash_file(index) != frontend['sha256']:
            raise ValueError('Published frontend changed from the compiled input')
        manifest = create_manifest(frozen, source, profile, published,
            json.loads((desktop / 'desktop-bundle.json').read_bytes()), frontend['sha256'])
        write_json(run / 'payload-manifest.json', manifest)
        report['applicationManifest'] = dict(path=str(run / 'payload-manifest.json'), sha256=hash_file(run / 'payload-manifest.json'))
        if source_files(root, contents=None) != source_manifest or (source['sourceCommit'] and
                clean_commit(root, source['sourceCommit']) != source['sourceTree']):
            raise ValueError('Product source changed during publishing')
        report['status'] = 'PASS_PUBLISHED_NOT_ASSEMBLED'
        write_json(run / 'publish-receipt.json', report)
        write_json(output / 'publish-current.json', dict(receipt=str(run / 'publish-receipt.json'), sha256=hash_file(run / 'publish-receipt.json')))
        return dict(status=report['status'], receipt=str(run / 'publish-receipt.json'))
    except Exception as error:
        report.update(status='FAIL', error=str(error))
        write_json(run / 'publish-receipt.json', report)
        raise


def publish_component(root, build_root, output, profile, build, source, frozen, run, env, level, sdk_binary,
                      project, binding, image_hash, jobs):
    destination = output / 'publish' / project.lower()
    slot_receipt = output / ('publish-' + project.lower() + '-files.json')
    proof_path = output / ('publish-' + project.lower() + '-proof.json')
    component = build['projectInputs']['NexusPipeline.' + project]
    sdk, sdk_hash = sdk_binary if binding is None else (None, None)
    ready = profile == 'production' and project in ('Host', 'Launcher')
    execution_level = 'asInvoker' if project in ('Installer', 'Uninstaller') else level
    locks = build['restoreLocks']
    restore_args = lock_arguments(locks)
    lock_files = {name: sha for name, sha in locks['files'].items()
                  if name.removesuffix('.packages.lock.json') in component['projectNames']} if locks else None
    publish_inputs = dict(component=component, profile=profile, executionLevel=execution_level,
                          runtime='win-x64', selfContained=False,
                          singleFile=True, nativeExtraction=True, readyToRun=ready, restoreLocks=lock_files,
                          sdkSha256=sdk_hash, boundImageSha256=image_hash,
                          tools={name: hash_file(root / 'tooling' / name) for name in ('product_publish.py', 'dotnet_bundle.py', 'verify_manifests.py')})
    if component.get('conservativeReasons'):
        publish_inputs['sourceSnapshotHash'] = source['sourceSnapshotHash']
    signature = digest(json.dumps(publish_inputs, sort_keys=True).encode())
    existing = inventory(destination)
    if proof_path.is_file():
        proof = json.loads(proof_path.read_bytes())
        if proof.get('inputs') == signature and proof.get('files') == existing:
            original = Path(proof['receipt'])
            original_proof = json.loads(original.read_bytes())
            if (hash_file(original) != proof['receiptSha256'] or original_proof.get('status') != 'PASS' or
                    original_proof.get('inputs') != signature or original_proof.get('files') != proof['files'] or
                    original_proof['bundle']['executionLevel'] != execution_level):
                raise ValueError('Original publish proof changed')
            return existing, dict(project=project, reusedReceipt=str(original), receiptSha256=proof['receiptSha256'])
    clear_publish_slot(destination, slot_receipt, existing)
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
    started = time.monotonic()
    temporary = run / (project.lower() + '-tmp')
    temporary.mkdir()
    intermediates = output / 'work' / project.lower() / 'obj'
    restore_receipt = output / ('publish-' + project.lower() + '-restore.json')
    restore_key = publish_restore_key(publish_inputs, command)
    reused_restore = reusable_restore(restore_receipt, intermediates, restore_key)
    if reused_restore:
        command.append('--no-restore')
    try:
        completed = subprocess.run(command, cwd=frozen, env={**env, 'TEMP': str(temporary), 'TMP': str(temporary)},
                                   capture_output=True, encoding='utf-8', errors='replace', timeout=600)
    finally:
        files = inventory(destination)
        write_json(slot_receipt, files)
    log = run / (project.lower() + '.log')
    log.write_bytes((completed.stdout + completed.stderr).encode('utf-8'))
    evidence = dict(project=project, command=command, exitCode=completed.returncode, elapsedSeconds=time.monotonic() - started,
                    log=str(log), logSha256=hash_file(log), reusedRestore=reused_restore)
    if completed.returncode:
        raise ValueError('Framework-dependent single-file publish failed: ' + str(log))
    if not reused_restore:
        assets = restore_inventory(intermediates)
        if assets and any(row['path'].endswith('/project.assets.json') for row in assets):
            write_json(restore_receipt, {'format': 'nexus.product.restore', 'version': 1,
                                         'inputs': restore_key, 'files': assets})
    entry = destination / ('NexusPipeline.' + project + '.exe')
    bundle = verify_publish(entry, project, sdk.read_bytes() if sdk else None)
    verify_execution_level(entry, execution_level)
    expected_subsystem = 3 if project == 'Installer' else 2
    if pe_subsystem(entry) != expected_subsystem:
        raise ValueError('Published executable subsystem differs from its GUI or console role')
    bundle['executionLevel'] = execution_level
    bundle['subsystem'] = expected_subsystem
    if len(files) != 1 or files[0]['path'] != entry.name:
        raise ValueError('Single-file publication contains additional runtime or debug files')
    project_receipt = run / (project.lower() + '-published.json')
    write_json(project_receipt, dict(status='PASS', inputs=signature, source=source, bundle=bundle,
                                   command=evidence, files=files))
    write_json(proof_path, dict(inputs=signature, files=files, receipt=str(project_receipt), receiptSha256=hash_file(project_receipt)))
    return files, evidence


def shared_sdk(build_root, binary_manifest):
    relative = 'NexusPipeline.Extensibility/release/NexusPipeline.Extensibility.dll'
    original = build_root / 'build/bin' / relative
    expected = next(item for item in binary_manifest if item['path'] == relative)
    return original, expected['sha256']


def publish_restore_key(inputs, command):
    files = [row for row in inputs['component']['files'] if row['path'].endswith(
        ('.csproj', '.props', '.targets', 'packages.lock.json', 'NuGet.Config', 'global.json'))]
    value = dict(command=command, files=files, context=inputs['component']['context'], locks=inputs['restoreLocks'])
    return digest(json.dumps(value, sort_keys=True).encode())


def restore_inventory(directory):
    paths = sorted(path for path in directory.rglob('*') if path.name in ('project.assets.json', 'project.nuget.cache')
                   or path.name.endswith(('.nuget.g.props', '.nuget.g.targets', '.nuget.dgspec.json')))
    result = []
    for path in paths:
        require_no_links(path)
        result.append(dict(path=path.relative_to(directory).as_posix(), sha256=hash_file(path)))
    return result


def reusable_restore(receipt, directory, key):
    if not receipt.is_file():
        return False
    value = json.loads(receipt.read_bytes())
    if value.get('format') != 'nexus.product.restore' or value.get('version') != 1 or value.get('inputs') != key:
        return False
    return bool(value['files']) and restore_inventory(directory) == value['files']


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
    run = output / 'runs' / (datetime.now(timezone.utc).strftime('%Y%m%dT%H%M%S') + '-' + uuid.uuid4().hex[:8])
    run.mkdir(parents=True)
    published = {}
    sdk_binary = shared_sdk(build_root, read_build_binaries(build))
    try:
        for project in ('Host', 'Maintenance', 'Launcher'):
            binding = BINDINGS.get(project)
            image_hash = published[binding[1]][0]['sha256'] if binding else None
            published[project], evidence = publish_component(source, build_root, output, 'test', build, build['source'],
                source, run, env, report['executionLevel'], sdk_binary, project, binding, image_hash, 2)
            report['commands'].append(evidence)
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
