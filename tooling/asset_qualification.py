"""Create and qualify the Windows installer, portable package and update archive."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import time
import sys
import urllib.request
import zipfile
import uuid
from source_snapshot import hash_file
from desktop_bundle import require_no_links
from product_assembly import PREFIX, ordered_inventory, owned_inventory, records, from_assembly
from source_snapshot import write_json
from datetime import datetime, timezone
from artifact_lock import artifact_lock
from build_product import python_inputs
from product_publish import MANIFEST, kind, product_version
import re
from product_publish import read_bundle, read_member
import hashlib
from product_publish import ASAR, ENTRY, HELPER, HOST, LAUNCHER, MANIFEST, canonical, kind
from desktop_bundle import safe_name
from product_assembly import valid_name


def execute(command, output, label, environment):
    with (output / (label + '.stdout.log')).open('wb') as stdout, (output / (label + '.stderr.log')).open('wb') as stderr:
        result = subprocess.run(command, stdout=stdout, stderr=stderr, env=environment,
            timeout=180, creationflags=subprocess.CREATE_NO_WINDOW)
    return dict(command=command, exitCode=result.returncode)


def probe(application, runtime, output, label, environment, expected_extensions):
    host = application / 'NexusPipeline.exe'
    version = subprocess.run([str(host), '--version'], capture_output=True, env=environment,
        timeout=20, creationflags=subprocess.CREATE_NO_WINDOW)
    if version.returncode or version.stdout.strip() != b'0.18.0.0':
        raise ValueError('Standalone version invocation failed')
    log = output / (label + '.host.stdout.log')
    with log.open('wb') as stdout, (output / (label + '.host.stderr.log')).open('wb') as stderr:
        process = subprocess.Popen([str(host), 'serve', '--runtime-root', str(runtime), '--port', '0'],
            stdout=stdout, stderr=stderr, env=environment, creationflags=subprocess.CREATE_NO_WINDOW)
        try:
            deadline = time.monotonic() + 60
            ready = None
            while time.monotonic() < deadline:
                if process.poll() is not None:
                    raise ValueError('Standalone Host exited before readiness')
                lines = log.read_text(encoding='utf-8').splitlines()
                if lines:
                    ready = json.loads(lines[0])
                    break
                time.sleep(0.1)
            if ready is None:
                raise ValueError('Standalone Host readiness timed out')
            with urllib.request.urlopen(ready['address'] + '/control/v1/status', timeout=10) as response:
                status = json.load(response)
            with urllib.request.urlopen(ready['address'] + '/control/v1/extensions', timeout=10) as response:
                extensions = json.load(response)['items']
            if status['processId'] != process.pid or status['instanceId'] != ready['instanceId']:
                raise ValueError('Standalone Host identity mismatch')
            installed = [item for item in extensions if item['isInstalled']]
            if sorted(item['extensionId'] for item in installed) != expected_extensions or any(not item['activationId'] for item in installed):
                raise ValueError('Default bundled extensions did not activate')
            if (application / 'plugins').exists() or (application / 'package-info/initial-extensions').exists():
                raise ValueError('First-install inputs were not consumed')
            if expected_extensions:
                initialized = json.loads((runtime / 'initial-extensions.json').read_bytes())
                if not initialized['complete'] or initialized['instanceId'] != ready['instanceId']:
                    raise ValueError('First-install completion was not bound to this instance')
            return dict(processId=process.pid, instanceId=ready['instanceId'], extensions=installed)
        finally:
            if process.poll() is None:
                process.terminate()
            process.wait(timeout=20)


def extract(portable, destination, application_records, initial_records):
    destination.mkdir()
    with zipfile.ZipFile(portable) as archive:
        metadata = {RECIPE, *GUIDES}
        expected = {record['path'] for record in application_records + initial_records} | metadata
        if len(archive.namelist()) != len(expected) or set(archive.namelist()) != expected:
            raise ValueError('Portable contains an unexpected or repeated member')
        for name in archive.namelist():
            path = destination / name
            if not path.resolve().is_relative_to(destination.resolve()):
                raise ValueError('Portable member escapes its destination')
        recipe = parse(archive.read(RECIPE))
        declared = recipe['includedFiles'] + recipe['bundledFiles']
        if recipe['packageKind'] != 'portable' or sorted(declared, key=lambda item: item['path']) != sorted(application_records + initial_records, key=lambda item: item['path']):
            raise ValueError('Portable recipe differs from the assembly')
        archive.extractall(destination)
    if owned_inventory(destination, application_records) != application_records:
        raise ValueError('Extracted Portable differs from the assembly')


def reject_missing_runtime(application, output, environment):
    empty = output / 'empty-dotnet'
    empty.mkdir()
    missing = dict(environment, DOTNET_ROOT=str(empty), DOTNET_ROOT_X64=str(empty), DOTNET_DISABLE_GUI_ERRORS='1')
    results = []
    for entry in ('NexusPipeline.exe', 'NexusPipeline.update.exe'):
        label = Path(entry).stem + '-missing-runtime'
        result = execute([str(application / entry), '--version'], output, label, missing)
        if result['exitCode'] & 0xffffffff != 0x80008083:
            raise ValueError('Framework-dependent executable did not reject the missing shared runtime')
        results.append(result)
    return results


def runtime_snapshot(runtime):
    directory = Path('\\\\?\\' + str(runtime)) if os.name == 'nt' else runtime
    objects = []
    for path in sorted([directory, *directory.rglob('*')]):
        require_no_links(path)
        status = path.stat()
        objects.append((path.relative_to(directory).as_posix(), status.st_dev, status.st_ino))
    return dict(files=ordered_inventory(directory), objects=objects)


def reinstall_setup(command, target, manager, records, preserved, owned, output, environment, expected_extensions):
    runtime = target / 'runtime'
    before = runtime_snapshot(runtime)
    if before['files'] != preserved:
        raise ValueError('Retained runtime differs from the completed native uninstall')
    installed = execute(command + ['/LOG=' + str(output / 'setup-reinstall.log')], output, 'setup-reinstall', environment)
    if installed['exitCode'] or owned_inventory(target, records) != records:
        raise ValueError('Retained Setup reinstall differs from the assembly')
    if runtime_snapshot(runtime) != before:
        raise ValueError('Retained Setup reinstall changed runtime bytes or physical objects')
    result = execute([str(manager / 'nexus-installer-worker.exe'), 'installer-state', 'inspect', '--root', str(target)],
        output, 'reinstall-ownership', environment)
    current = json.loads((output / 'reinstall-ownership.stdout.log').read_bytes())
    if result['exitCode'] or current != owned:
        raise ValueError('Retained Setup reinstall changed installation or runtime identity')
    host = probe(target, runtime, output, 'reinstall', environment, expected_extensions)
    if host['instanceId'] != owned['runtimeId']:
        raise ValueError('Reinstalled Host did not reopen the original runtime')
    after = runtime_snapshot(runtime)
    removed = execute([str(target / 'uninstall/unins000.exe'), '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART',
        '/LOG=' + str(output / 'reinstall-uninstall.log')], output, 'reinstall-uninstall', environment)
    if removed['exitCode'] or owned_inventory(target, records) or runtime_snapshot(runtime) != after:
        raise ValueError('Reinstalled native uninstall did not preserve runtime data')
    return dict(installation=installed, ownership=current, runtimeFilesPreserved=len(preserved),
        runtimePhysicalObjectsPreserved=len(before['objects']), host=host, uninstall=removed)


def qualify_setup(setup, output, records, environment, results, profile, version, expected_extensions):
    import winreg
    key = r'Software\Microsoft\Windows\CurrentVersion\Uninstall\NexusPipeline.PerUser_is1'
    if profile == 'test':
        fixture = output / 'installer-context'
        fixture.mkdir()
        scope = uuid.uuid4().hex
        (fixture / '.nexus-installer-fixture').write_text(scope, encoding='ascii')
        environment = dict(environment, NEXUS_TEST_ROOT=str(fixture))
        key = 'Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\NexusPipeline.Tests.' + scope + '_is1'
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, key):
            raise ValueError('Existing installer registration must remain untouched')
    except FileNotFoundError:
        pass
    target = output / 'setup'
    target.mkdir()
    sentinel = target / 'preserve-existing.txt'
    sentinel.write_bytes(b'Existing files must prevent installation.\n')
    command = [str(setup), '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-',
        '/LANG=en', '/DIR=' + str(target), '/GROUP=NexusPipeline qualification', '/NOICONS']
    rejected = execute(command + ['/LOG=' + str(output / 'setup-reject.log')], output, 'setup-reject', environment)
    if rejected['exitCode'] == 0 or list(target.iterdir()) != [sentinel]:
        raise ValueError('Setup failed to reject a nonempty destination')
    if sentinel.read_bytes() != b'Existing files must prevent installation.\n':
        raise ValueError('Setup altered the existing destination')
    sentinel.unlink()
    results['setupReject'] = rejected
    installed = execute(command + ['/LOG=' + str(output / 'setup-install.log')], output, 'setup-install', environment)
    results['setupInstall'] = installed
    if installed['exitCode'] or owned_inventory(target, records) != records:
        raise ValueError('Setup installation differs from the assembly')
    manager = fixture / 'installer-manager' if profile == 'test' else Path(os.environ['LOCALAPPDATA']) / 'NexusPipeline/installer'
    inspect = execute([str(manager / 'nexus-installer-worker.exe'), 'installer-state', 'inspect', '--root', str(target)],
        output, 'setup-ownership', environment)
    results['setupOwnership'] = inspect
    owned = json.loads((output / 'setup-ownership.stdout.log').read_bytes())
    if inspect['exitCode'] or owned['kind'] != 'owned' or owned['productVersion'] != version:
        raise ValueError('Actual Setup did not register its installation ownership')
    results['installedOwnership'] = owned
    results['setupHost'] = probe(target, target / 'runtime', output, 'setup', environment, expected_extensions)
    marker = target / 'runtime/user-preservation.txt'
    marker.write_bytes(b'User data survives uninstall.\n')
    preserved = runtime_snapshot(target / 'runtime')['files']
    uninstalled = execute([str(target / 'uninstall/unins000.exe'), '/VERYSILENT', '/SUPPRESSMSGBOXES',
        '/NORESTART', '/LOG=' + str(output / 'setup-uninstall.log')], output, 'setup-uninstall', environment)
    results['setupUninstall'] = uninstalled
    if uninstalled['exitCode'] or owned_inventory(target, records):
        raise ValueError('Setup uninstall failed to remove its application')
    if runtime_snapshot(target / 'runtime')['files'] != preserved:
        raise ValueError('Setup uninstall changed runtime data')
    inspect = execute([str(manager / 'nexus-installer-worker.exe'), 'installer-state', 'inspect', '--root', str(target)],
        output, 'uninstall-ownership', environment)
    retained = json.loads((output / 'uninstall-ownership.stdout.log').read_bytes())
    if inspect['exitCode'] or retained['kind'] != 'retained' or retained['runtimeId'] != owned['runtimeId']:
        raise ValueError('Actual native uninstall did not retain its owned runtime identity')
    results['retainedOwnership'] = retained
    results['preservedRuntime'] = preserved
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, key):
            raise ValueError('Setup uninstall left its registration')
    except FileNotFoundError:
        pass
    results['retainedReinstall'] = reinstall_setup(command, target, manager, records, preserved, owned, output, environment, expected_extensions)


def run(args):
    output = args.output.absolute()
    for path in (output, args.assets_receipt, args.assembly_receipt):
        require_no_links(path)
    if output.exists():
        raise ValueError('Qualification output must be a new isolated directory')
    assets = json.loads(args.assets_receipt.read_bytes())
    assembly = json.loads(args.assembly_receipt.read_bytes())
    if assets['status'] != 'PASS_THREE_ASSETS_BUILT_NOT_QUALIFIED' or hash_file(args.assembly_receipt) != assets['assembly']['sha256']:
        raise ValueError('Assets do not bind the specified assembly')
    paths = {}
    for item in assets['assets']:
        path = args.assets_receipt.parent / item['name']
        if path.stat().st_size != item['sizeBytes'] or hash_file(path) != item['sha256']:
            raise ValueError('Asset identity mismatch')
        paths[item['name'].rsplit('-', 1)[-1]] = path
    output.mkdir(parents=True)
    runtime_root = args.dotnet_root
    require_no_links(runtime_root)
    if not runtime_root.is_absolute() or not (runtime_root / 'dotnet.exe').is_file():
        raise ValueError('Specify the installed x64 .NET 10 root for runtime qualification')
    environment = dict(os.environ, TEMP=str(output), TMP=str(output), DOTNET_ROOT=str(runtime_root),
        DOTNET_ROOT_X64=str(runtime_root), DOTNET_MULTILEVEL_LOOKUP='0',
        DOTNET_BUNDLE_EXTRACT_BASE_DIR=str(output / 'bundle-extraction'))
    report = dict(status='RUNNING', assetsReceiptSha256=hash_file(args.assets_receipt),
        assemblyReceiptSha256=hash_file(args.assembly_receipt), results={})
    try:
        portable = output / 'portable'
        initial = from_assembly(assembly)
        selected = initial.get(PREFIX + 'selection.json')
        expected_extensions = sorted(json.loads(selected)['extensionIds']) if selected is not None else []
        extract(paths['Portable.zip'], portable, assembly['files'], records(initial))
        report['results']['missingRuntime'] = reject_missing_runtime(portable, output, environment)
        report['results']['portableHost'] = probe(portable, portable / 'runtime', output, 'portable', environment, expected_extensions)
        version = json.loads((portable / MANIFEST).read_bytes())['productVersion']
        qualify_setup(paths['Setup.exe'], output, assembly['files'], environment, report['results'], assembly['profile'], version, expected_extensions)
        report['status'] = 'PASS_SETUP_PORTABLE_RUNTIME'
        report['scope'] = 'Original assets, exact single-file payload, missing-runtime rejection, HTTP startup with installed .NET 10, default plugins, nonempty target rejection, actual Setup registration, retained-data reinstall with preserved runtime bytes and physical objects, original installation/runtime identity and actual native uninstall preserving exact runtime data. Desktop, data deletion and active current-generation transition qualification are separate.'
    except Exception as error:
        report.update(status='FAIL', error=str(error))
        raise
    finally:
        write_json(output / 'qualification.json', report)
    return dict(status=report['status'], receipt=str(output / 'qualification.json'))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ('assets-receipt', 'assembly-receipt', 'output', 'dotnet-root'):
        parser.add_argument('--' + name, required=True, type=Path)
    print(json.dumps(run(parser.parse_args()), indent=2))


COMPILER_SHA256 = '0a8757031b33777e4c9cbffee40f11a5062b36d25cbe144c1db73b6102b80ad7'
CHINESE_SHA256 = '7d544b9bb1d142cfa11f2e5d3cc8abe2e55f8e066c5124e3772675aa236e1278'


def read_assembly(directory):
    require_no_links(directory)
    receipt = directory / 'assembly.json'
    assembly = json.loads(receipt.read_bytes())
    if assembly.get('status') != 'PASS_APPLICATION_ASSEMBLED' or owned_inventory(directory, assembly['files']) != assembly['files']:
        raise ValueError('Application assembly is incomplete or changed')
    source = assembly['source']
    manifest = json.loads(Path(source['sourceManifestPath']).read_bytes())
    version = product_version(Path(source['exportRoot']), manifest['files'])
    version_key(version)
    return assembly, version, dict(path=str(receipt), sha256=hash_file(receipt))


def write_archive(path, files):
    with zipfile.ZipFile(path, 'x', compression=zipfile.ZIP_DEFLATED, compresslevel=6, allowZip64=False) as archive:
        for name, original in sorted(files.items()):
            info = zipfile.ZipInfo(name, date_time=(1980, 1, 1, 0, 0, 0))
            info.compress_type = zipfile.ZIP_DEFLATED
            info.create_system = 3
            info.external_attr = 0o100644 << 16
            if isinstance(original, bytes):
                archive.writestr(info, original)
            else:
                info.file_size = original.stat().st_size
                with archive.open(info, 'w') as destination, original.open('rb') as source:
                    import shutil
                    shutil.copyfileobj(source, destination)
    with zipfile.ZipFile(path) as archive:
        if set(archive.namelist()) != set(files) or archive.testzip() is not None or any(item.extract_version > 20 for item in archive.infolist()):
            raise ValueError('Distribution archive verification failed')


def prepare_output(root, output):
    if output.is_relative_to(root) or root.is_relative_to(output):
        raise ValueError('Use an external candidate output directory')
    if output.exists() and any(output.iterdir()):
        saved = json.loads((output / 'assets-receipt.json').read_bytes())
        previous = {item['name']: item for item in saved['assets']}
        allowed = {'assets-receipt.json', 'installer.iss', 'installer.log', 'runs'} | previous.keys()
        if saved['status'] != 'PASS_THREE_ASSETS_BUILT_NOT_QUALIFIED' or any(path.name not in allowed for path in output.iterdir()):
            raise ValueError('Candidate workspace is incomplete or contains unowned material')
        if any(hash_file(output / name) != row['sha256'] for name, row in previous.items()):
            raise ValueError('Previous candidate bytes changed')
    run = output / 'runs' / uuid.uuid4().hex
    run.mkdir(parents=True)
    names = ('installer.iss', 'installer-runtime.iss', 'installer-lifecycle.iss',
             'runtime-dependencies.json', 'ChineseSimplified.isl')
    producers = python_inputs(root, ['asset_qualification.py']) | {root / 'tooling' / name for name in names}
    return run, [dict(path=path.relative_to(root).as_posix(), sha256=hash_file(path)) for path in sorted(producers)]


def application_manifest(directory, assembly, version):
    pointer = assembly['publishReceipt']
    receipt = Path(pointer['receipt'])
    if hash_file(receipt) != pointer['sha256']:
        raise ValueError('Bound publication receipt changed')
    published = json.loads(receipt.read_bytes())
    manifest_bytes = (directory / MANIFEST).read_bytes()
    if hash_file(directory / MANIFEST) != published['applicationManifest']['sha256']:
        raise ValueError('Application manifest differs from its publication')
    manifest = json.loads(manifest_bytes)
    expected = [dict(**item, kind=kind(item['path'])) for item in assembly['files']
                if item['path'] != MANIFEST]
    if (manifest['schemaVersion'] != 1 or manifest['installationGeneration'] != 'v1' or
            manifest['productVersion'] != version or manifest['files'] != expected):
        raise ValueError('Public manifest differs from the assembled application')
    return manifest, manifest_bytes


def transport(application, manifest, manifest_bytes, package_kind, bundled, initial):
    recipe = create(manifest, manifest_bytes, package_kind, bundled_files=bundled, base=None, base_files=None)
    files = {item['path']: application / item['path'] for item in recipe['includedFiles'] + recipe['bundledFiles']}
    files.update(initial or {})
    files.update(guides(recipe))
    files[RECIPE] = encode(recipe)
    size = sum(len(value) if isinstance(value, bytes) else value.stat().st_size for value in files.values())
    if len(files) > 4096 or size > 536870912:
        raise ValueError('Distribution transport exceeds the public admission bound')
    return files


def installer(root, application, assembly, version, output, compiler):
    require_no_links(compiler)
    if hash_file(compiler) != COMPILER_SHA256:
        raise ValueError('Installer compiler is not the pinned executable')
    chinese = root / 'tooling/ChineseSimplified.isl'
    if hash_file(chinese) != CHINESE_SHA256:
        raise ValueError('Installer translation changed')
    values = dict(VERSION=version, OUTPUT=str(output), CHINESE=str(chinese))
    if any(any(character in value for character in ('"', '\n', '\r', ';')) for value in (*values.values(), str(application))):
        raise ValueError('Installer input cannot be represented safely')
    rows = []
    for item in assembly['files']:
        relative = Path(item['path'])
        source = application / relative
        suffix = '' if relative.parent == Path('.') else '\\' + str(relative.parent)
        rows.append(f'Source: "{source}"; DestDir: "{{app}}{suffix}"; Flags: ignoreversion; Check: NewInstallation')
        rows.append(f'Source: "{source}"; DestDir: "{{tmp}}\\nexus-transition-payload{suffix}"; '
                    'Flags: ignoreversion; Check: not NewInstallation')
    for name, value in from_assembly(assembly).items():
        source = output / Path(name).name if isinstance(value, bytes) else value
        if isinstance(value, bytes):
            source.write_bytes(value)
        rows.append(f'Source: "{source}"; DestDir: "{{tmp}}\\nexus-initial-extensions"; '
                    'Flags: ignoreversion deleteafterinstall; Check: NewInstallation')
    pointer = assembly['publishReceipt']
    receipt = Path(pointer['receipt'])
    if hash_file(receipt) != pointer['sha256']:
        raise ValueError('Installer publication receipt changed')
    publication = json.loads(receipt.read_bytes())
    worker = publication['installerWorker']
    worker_path = Path(worker['path'])
    require_no_links(worker_path)
    if any(character in str(worker_path) for character in ('"', '\n', '\r', ';')):
        raise ValueError('Installer worker path cannot be represented safely')
    if worker['file']['path'] != 'NexusPipeline.Installer.exe' or worker_path.stat().st_size != worker['file']['sizeBytes'] or hash_file(worker_path) != worker['file']['sha256']:
        raise ValueError('Private installer worker changed')
    rows.append(f'Source: "{worker_path}"; DestName: "nexus-installer-input.exe"; Flags: dontcopy')
    facade = publication['uninstallerEntry']
    facade_path = Path(facade['path'])
    require_no_links(facade_path)
    if (any(character in str(facade_path) for character in ('"', '\n', '\r', ';')) or
            facade['workerSha256'] != worker['file']['sha256'] or facade['file']['path'] != 'NexusPipeline.Uninstaller.exe' or
            facade_path.stat().st_size != facade['file']['sizeBytes'] or hash_file(facade_path) != facade['file']['sha256']):
        raise ValueError('Public uninstaller entry changed')
    rows.append(f'Source: "{facade_path}"; DestDir: "{{app}}"; DestName: "NexusPipeline.uninstall.exe"; Flags: ignoreversion; Check: NewInstallation')
    rows.append(f'Source: "{application / MANIFEST}"; DestName: "nexus-installer-target.json"; Flags: dontcopy')
    values['FILES'] = '\n'.join(rows)
    values['RUNTIME_CODE'] = render_runtime(root, application, worker_path, facade_path)
    values.update(render_lifecycle(root, application, {**assembly, 'installerWorker': worker, 'uninstallerEntry': facade}))
    script = (root / 'tooling/installer.iss').read_text(encoding='utf-8')
    for key, value in values.items():
        script = script.replace('@@' + key + '@@', value)
    script_path = output / 'installer.iss'
    script_path.write_text(script, encoding='utf-8-sig', newline='\n')
    result = subprocess.run([str(compiler), '/Qp', str(script_path)], capture_output=True, timeout=600)
    (output / 'installer.log').write_bytes(result.stdout + result.stderr)
    if result.returncode:
        raise ValueError('Installer compilation failed; inspect installer.log')


def build_assets(args):
    root = Path(__file__).resolve().parent.parent
    output = args.output.absolute()
    require_no_links(output)
    if root == output or root in output.parents or output in root.parents:
        raise ValueError('Use an external candidate output directory')
    with artifact_lock(output):
        return build_locked(args)


def build_locked(args):
    root = Path(__file__).resolve().parent.parent
    assembly, version, identity = read_assembly(args.assembly_root)
    output = args.output.absolute()
    require_no_links(output)
    run, inputs = prepare_output(root, output)
    report = dict(status='RUNNING', profile=assembly['profile'], assembly=identity, assets=[], producerInputs=inputs)
    try:
        application = args.assembly_root
        base = 'NexusPipeline-v' + version + '-win-x64-'
        manifest, manifest_bytes = application_manifest(application, assembly, version)
        initial = from_assembly(assembly)
        write_archive(run / (base + 'Portable.zip'), transport(application, manifest, manifest_bytes, 'portable', records(initial), initial))
        write_archive(run / (base + 'Update.zip'), transport(application, manifest, manifest_bytes, 'update', [], initial=None))
        report['updateManifestSha256'] = hash_file(application / MANIFEST)
        installer(root, application, assembly, version, run, args.compiler)
        if owned_inventory(application, assembly['files']) != assembly['files'] or hash_file(Path(identity['path'])) != identity['sha256']:
            raise ValueError('Candidate source application changed')
        if any(hash_file(root / item['path']) != item['sha256'] for item in inputs):
            raise ValueError('Asset producer source changed')
        report['assets'] = [dict(name=base + suffix, sizeBytes=(run / (base + suffix)).stat().st_size,
            sha256=hash_file(run / (base + suffix))) for suffix in ('Setup.exe', 'Portable.zip', 'Update.zip')]
        for item in report['assets']:
            (run / item['name']).replace(output / item['name'])
        report['status'] = 'PASS_THREE_ASSETS_BUILT_NOT_QUALIFIED'
    except Exception as error:
        report.update(status='FAIL', error=str(error))
        raise
    finally:
        write_json(run / 'assets-receipt.json', report)
    write_json(output / 'assets-receipt.json', report)
    return dict(status=report['status'], receipt=str(output / 'assets-receipt.json'))


def assets_main(argv):
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ('assembly-root', 'output', 'compiler'):
        parser.add_argument('--' + name, type=Path, required=True)
    print(json.dumps(build_assets(parser.parse_args(argv)), indent=2))


LIFECYCLE_SCRIPT = 'tooling/installer-lifecycle.iss'
CONTEXT = r'''
function InstallerAppId(Param: String): String;
begin
  Result := 'NexusPipeline.PerUser';
end;

function InstallerManager: String;
begin
  Result := ExpandConstant('{localappdata}\NexusPipeline\installer');
end;

function InstallerDesktop(Param: String): String;
begin
  Result := ExpandConstant('{userdesktop}');
end;

function InstallerGroup(Param: String): String;
begin
  Result := ExpandConstant('{userprograms}\NexusPipeline');
end;
'''
TEST_CONTEXT = r'''
function InstallerFixture: String;
begin
  Result := GetEnv('NEXUS_TEST_ROOT');
  if (Result = '') or HasLinkInPath(Result) or not DirExists(Result) then
    RaiseException('This test installer requires its isolated test context.');
  Result := RemoveBackslashUnlessRoot(ExpandFileName(Result));
end;

function InstallerScope: String;
var
  Path: String;
  Bytes: AnsiString;
  I: Integer;
begin
  Path := AddBackslash(InstallerFixture) + '.nexus-installer-fixture';
  if HasLinkInPath(Path) or not LoadStringFromFile(Path, Bytes) or (Length(Bytes) <> 32) then
    RaiseException('The test installation context could not be verified.');
  Result := String(Bytes);
  for I := 1 to Length(Result) do
    if Pos(Result[I], '0123456789abcdef') = 0 then
      RaiseException('The test installation context could not be verified.');
end;

function InstallerAppId(Param: String): String;
begin
  Result := 'NexusPipeline.Tests.' + InstallerScope;
end;

function InstallerManager: String;
begin
  Result := AddBackslash(InstallerFixture) + 'installer-manager';
end;

function InstallerDesktop(Param: String): String;
begin
  Result := AddBackslash(InstallerFixture) + 'desktop';
end;

function InstallerGroup(Param: String): String;
begin
  Result := AddBackslash(InstallerFixture) + 'programs\NexusPipeline';
end;
'''


def render_lifecycle(root, application, assembly):
    if assembly['profile'] not in ('test', 'production'):
        raise ValueError('Unsupported installer profile')
    records = {item['path']: item for item in assembly['files']}
    worker = assembly['installerWorker']
    helper = worker['file']
    facade = assembly['uninstallerEntry']['file']
    manifest = records['resources/payload-manifest.json']
    from pathlib import Path
    for item, path in ((helper, Path(worker['path'])), (manifest, application / manifest['path'])):
        if re.fullmatch('[0-9a-f]{64}', item['sha256']) is None or hash_file(path) != item['sha256']:
            raise ValueError('Installer lifecycle input changed')
    code = (root / LIFECYCLE_SCRIPT).read_text(encoding='utf-8')
    values = dict(CONTEXT_CODE=TEST_CONTEXT if assembly['profile'] == 'test' else CONTEXT,
        HELPER_SHA256=helper['sha256'], MANIFEST_SHA256=manifest['sha256'], UNINSTALL_SHA256=facade['sha256'],
        INITIAL_ARGUMENT=("' --initial-extensions \"' + ExpandConstant('{tmp}\\nexus-initial-extensions') + '\"'"
                          if assembly.get('initialExtensions') else "''"))
    for key, value in values.items():
        code = code.replace('@@' + key + '@@', value)
    if '@@' in code:
        raise ValueError('Unbound installer lifecycle input')
    return dict(APP_ID='{code:InstallerAppId}' if assembly['profile'] == 'test' else 'NexusPipeline.PerUser',
        PREVIOUS_LANGUAGE='no' if assembly['profile'] == 'test' else 'yes', LIFECYCLE_CODE=code)


LOCK = 'tooling/runtime-dependencies.json'
RUNTIME_SCRIPT = 'tooling/installer-runtime.iss'
FRAMEWORKS = ('Microsoft.NETCore.App', 'Microsoft.AspNetCore.App')


def read_dependencies(root):
    value = json.loads((root / LOCK).read_bytes())
    if set(value) != {'schemaVersion', 'dependencies'} or value['schemaVersion'] != 1 or len(value['dependencies']) != 2:
        raise ValueError('Invalid Setup runtime lock')
    result = {}
    for item in value['dependencies']:
        if (set(item) != {'framework', 'minimumVersion', 'version', 'rid', 'url', 'sizeBytes', 'sha512', 'sha256', 'metadataUrl'} or
                item['framework'] not in FRAMEWORKS or item['framework'] in result or item['rid'] != 'win-x64' or
                item['minimumVersion'] != '10.0.0' or item['version'] != '10.0.14' or
                type(item['sizeBytes']) is not int or not 0 < item['sizeBytes'] <= 134217728 or
                re.fullmatch('[a-f0-9]{64}', item['sha256']) is None or re.fullmatch('[a-f0-9]{128}', item['sha512']) is None or
                item['metadataUrl'] != 'https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json'):
            raise ValueError('Invalid Setup runtime identity')
        prefix = 'Runtime/' if item['framework'] == FRAMEWORKS[0] else 'aspnetcore/Runtime/'
        name = 'dotnet-runtime-' if item['framework'] == FRAMEWORKS[0] else 'aspnetcore-runtime-'
        expected = 'https://builds.dotnet.microsoft.com/dotnet/' + prefix + item['version'] + '/' + name + item['version'] + '-win-x64.exe'
        if item['url'] != expected:
            raise ValueError('Setup runtime must use its fixed official package')
        result[item['framework']] = item
    return result


def required_frameworks(application, installer, uninstaller):
    result = {}
    programs = [(application / 'NexusPipeline.exe', 'Host'), (application / 'NexusPipeline.update.exe', 'Maintenance'),
                (application / 'resources/desktop/NexusPipeline.Launcher.exe', 'Launcher')]
    if installer is not None:
        programs.append((installer, 'Installer'))
    if uninstaller is not None:
        programs.append((uninstaller, 'Uninstaller'))
    for path, project in programs:
        with path.open('rb') as stream:
            files = read_bundle(stream)
            raw = read_member(stream, files, 'NexusPipeline.' + project + '.runtimeconfig.json', 4)
        options = json.loads(raw)['runtimeOptions']
        if 'includedFrameworks' in options:
            raise ValueError('Setup requires framework-dependent product programs')
        if options.get('rollForward') not in (None, 'Minor', 'LatestPatch') or options.get('applyPatches') is False:
            raise ValueError('Setup requires product framework patch roll-forward')
        frameworks = options.get('frameworks') or [options['framework']]
        for framework in frameworks:
            name, version = framework['name'], framework['version']
            if name not in FRAMEWORKS or name in result and result[name] != version:
                raise ValueError('Conflicting product framework declarations')
            result[name] = version
    if set(result) != set(FRAMEWORKS):
        raise ValueError('Product framework closure is incomplete')
    return result


def render_runtime(root, application, installer, uninstaller):
    dependencies = read_dependencies(root)
    required = required_frameworks(application, installer, uninstaller)
    for framework in FRAMEWORKS:
        item = dependencies[framework]
        if required[framework] != item['minimumVersion']:
            raise ValueError('Setup runtime minimum differs from the actual program')
    core, web = (dependencies[name] for name in FRAMEWORKS)
    values = {'CORE_MINIMUM': core['minimumVersion'], 'WEB_MINIMUM': web['minimumVersion'], 'WEB_VERSION': web['version'],
              'CORE_INSTALL': install_call(core, 'CoreVersion', 'CoreDescription'),
              'WEB_INSTALL': install_call(web, "'" + web['minimumVersion'] + "'", "'ASP.NET Core Runtime 10 x64'")}
    script = (root / RUNTIME_SCRIPT).read_text(encoding='utf-8')
    for name, value in values.items():
        script = script.replace('@@' + name + '@@', value)
    return script


def install_call(item, minimum, description):
    url = item['url']
    package = ', '.join(f"'{value}'" for value in (url, url.rsplit('/', 1)[1], item['sha256']))
    return f"InstallFramework('{item['framework']}', {minimum}, '{item['version']}', {description}, {package}, NeedsRestart)"


RECIPE = 'package-info/recipe.json'
GUIDES = ('package-info/README.zh-CN.md', 'package-info/README.en-US.md')
CAPABILITIES = ['payload-manifest-v1', 'single-delta-v1', 'transaction-recovery-v1']
FIELDS = {'schemaVersion', 'packageKind', 'product', 'rid', 'installationGeneration', 'target', 'base', 'requirements',
          'includedFiles', 'reusedFiles', 'removedFiles', 'bundledFiles', 'manualCover'}


def require(condition, message):
    if not condition:
        raise ValueError('Update recipe: ' + message)


def fields(value, names):
    require(type(value) is dict and set(value) == set(names), 'unknown or missing fields')


def digest(value):
    return type(value) is str and re.fullmatch('[a-f0-9]{64}', value) is not None


def version_key(value):
    require(type(value) is str and re.fullmatch(r'(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-(beta|rc)\.([1-9][0-9]*))?', value), 'version')
    main, _, suffix = value.partition('-')
    stage, _, number = suffix.partition('.')
    numbers = tuple(map(int, main.split('.')))
    require(all(number <= 2147483647 for number in numbers), 'version component bound')
    return (*numbers, {'beta': 0, 'rc': 1, '': 2}[stage], int(number or 0))


def file_map(items, bundled):
    require(type(items) is list and len(items) <= 4096, 'file count')
    result, folded, total = {}, set(), 0
    for item in items:
        fields(item, ('path', 'sizeBytes', 'sha256'))
        name = safe_name(item['path'])
        require(len(name) <= 240, 'path bound')
        if bundled:
            require(valid_name(name), 'initial extension path')
        elif name != MANIFEST:
            kind(name)
        require(name.casefold() not in folded and type(item['sizeBytes']) is int and 0 <= item['sizeBytes'] <= 268435456 and digest(item['sha256']), 'file identity')
        total += item['sizeBytes']
        require(total <= 536870912, 'byte bound')
        folded.add(name.casefold()); result[name] = item
    return result


def validate(recipe):
    fields(recipe, FIELDS)
    require(type(recipe['schemaVersion']) is int and recipe['schemaVersion'] == 1 and recipe['packageKind'] in ('portable', 'update') and
        recipe['product'] == 'NexusPipeline' and recipe['rid'] == 'win-x64' and recipe['installationGeneration'] == 'v1', 'identity')
    target = recipe['target']
    fields(target, ('version', 'buildId', 'frontendHash', 'payloadManifestSha256'))
    target_version = version_key(target['version'])
    require(all(digest(target[name]) for name in ('buildId', 'frontendHash', 'payloadManifestSha256')), 'target identity')
    fields(recipe['requirements'], ('readerProtocol', 'requiredCapabilities', 'routeId'))
    require(recipe['requirements'] == dict(readerProtocol=1, requiredCapabilities=CAPABILITIES, routeId='no-store-change-v1'), 'reader requirements')
    included, reused, removed = (file_map(recipe[name], bundled=False) for name in ('includedFiles', 'reusedFiles', 'removedFiles'))
    bundled = file_map(recipe['bundledFiles'], bundled=True)
    require(not bundled or recipe['packageKind'] == 'portable', 'bundled update files')
    names = [name.casefold() for name in (*included, *reused, *removed)]
    require(len(names) == len(set(names)) and len(names) <= 4096, 'overlapping application sets')
    combined = included | reused
    required = {HOST, HELPER, LAUNCHER, 'README.md', ENTRY, ASAR}
    require(required <= combined.keys() and all(combined[name]['sizeBytes'] > 0 for name in required), 'required application files')
    require(MANIFEST in included and included[MANIFEST]['sha256'] == target['payloadManifestSha256'], 'manifest identity')
    target_names = {name.casefold() for name in (*combined, *bundled)}
    require(not any('/'.join(name.split('/')[:index]) in target_names for name in target_names for index in range(1, len(name.split('/')))), 'file directory collision')
    require(len(target_names) <= 4096 and sum(item['sizeBytes'] for item in (*combined.values(), *bundled.values())) <= 536870912, 'target bound')
    base = recipe['base']
    if base is not None:
        fields(base, ('releaseTag', 'releaseId', 'assetId', 'assetSha256', 'payloadManifestSha256'))
        require(type(base['releaseTag']) is str and base['releaseTag'].startswith('v') and
            version_key(base['releaseTag'][1:]) < target_version and
            all(type(base[name]) is int and 1 <= base[name] <= 9007199254740991 for name in ('releaseId', 'assetId')) and
            all(digest(base[name]) for name in ('assetSha256', 'payloadManifestSha256')), 'exact base identity')
    require(not (reused or removed) or base is not None, 'missing exact base')
    require(recipe['packageKind'] != 'portable' or base is None and not reused and not removed, 'portable must be complete')
    manual = recipe['manualCover']
    fields(manual, ('allowed', 'minimumSourceVersion', 'exactBaseRequired', 'requiresPostStartReconciliation', 'reason'))
    require(all(type(manual[name]) is bool for name in ('allowed', 'exactBaseRequired', 'requiresPostStartReconciliation')) and
        version_key(manual['minimumSourceVersion']) <= target_version and
        type(manual['reason']) is str and 0 < len(manual['reason']) <= 256, 'manual cover')
    require(not manual['allowed'] or recipe['packageKind'] == 'update' and base is not None and not removed and
        manual['minimumSourceVersion'] == base['releaseTag'][1:] and
        manual['exactBaseRequired'] and manual['requiresPostStartReconciliation'], 'unsafe manual cover')
    return recipe


def create(application, manifest_bytes, package_kind, base, base_files, bundled_files):
    require(application['schemaVersion'] == 1 and application['installationGeneration'] == 'v1' and
        json.loads(manifest_bytes) == application, 'application manifest')
    target_files = [{key: item[key] for key in ('path', 'sizeBytes', 'sha256')} for item in application['files']]
    target_files.append(dict(path=MANIFEST, sizeBytes=len(manifest_bytes), sha256=hashlib.sha256(manifest_bytes).hexdigest()))
    target, previous = file_map(target_files, bundled=False), file_map(base_files or [], bundled=False)
    require((base is None) == (not previous), 'base inventory required')
    if base is not None:
        fields(base, ('releaseTag', 'releaseId', 'assetId', 'assetSha256', 'payloadManifestSha256'))
        require(MANIFEST in previous and previous[MANIFEST]['sha256'] == base['payloadManifestSha256'], 'base manifest binding')
    reused = [item for name, item in target.items() if name != MANIFEST and previous.get(name) == item]
    included = [item for item in target.values() if item not in reused]
    removed = [item for name, item in previous.items() if name not in target]
    manual = package_kind == 'update' and base is not None and not removed and HELPER in previous
    return validate(dict(schemaVersion=1, packageKind=package_kind, product='NexusPipeline', rid='win-x64', installationGeneration='v1',
        target=dict(version=application['productVersion'], buildId=application['buildId'], frontendHash=application['frontendHash'],
            payloadManifestSha256=target[MANIFEST]['sha256']), base=base,
        requirements=dict(readerProtocol=1, requiredCapabilities=CAPABILITIES, routeId='no-store-change-v1'),
        includedFiles=sorted(included, key=lambda item:item['path']), reusedFiles=sorted(reused, key=lambda item:item['path']),
        removedFiles=sorted(removed, key=lambda item:item['path']), bundledFiles=sorted(bundled_files or [], key=lambda item:item['path']),
        manualCover=dict(allowed=manual, minimumSourceVersion=base['releaseTag'][1:] if base else application['productVersion'],
            exactBaseRequired=base is not None,
            requiresPostStartReconciliation=True, reason='exact-base-online-reconciliation' if manual else 'use-setup-or-new-portable-directory')))


def encode(recipe):
    return canonical(validate(recipe))


def parse(raw):
    require(type(raw) is bytes and 0 < len(raw) <= 2097152 and not raw.startswith(b'\xef\xbb\xbf'), 'metadata bound or encoding')
    def pairs(items):
        value = {}
        for key, item in items:
            require(key not in value, 'duplicate metadata field')
            value[key] = item
        return value
    return validate(json.loads(raw, object_pairs_hook=pairs))


def guides(recipe):
    validate(recipe)
    target, base = recipe['target'], recipe['base']
    identity = (f"Target / 目标: {target['version']}\nBuild: {target['buildId']}\nPlatform / 平台: win-x64 / v1\n"
        f"Exact baseline / 精确基线: {base['releaseTag'] + ' / ' + base['payloadManifestSha256'] if base else 'none / 无'}\n")
    chinese = 'Setup 用于安装或维护安装版；Portable 用于新的空目录。Update 交由宿主执行，包内说明和配方不覆盖应用文件。\n更新、移动或备份前退出本实例的宿主、桌面、托盘与任务进程，保留 runtime 和已有插件。\n'
    english = 'Use Setup for installation or installed-instance maintenance and Portable for a new empty directory. Let the Host apply Update; package metadata does not own application files.\nExit the instance Host, desktop, tray and task processes before updating, moving or backing up; preserve runtime and existing plugins.\n'
    if recipe['manualCover']['allowed']:
        chinese += '仅上列精确基线允许手动覆盖。先在实例外保留完整备份，仅复制下列包含文件，保留复用文件；不要复制 package-info 或改动用户数据。重启后需在线确权或同版本 Setup 完成安装归属校验；失败时退出已核验进程并恢复匹配的应用与状态，保留未知进程和 journal。\n'
        english += 'Manual copying requires the exact baseline above. Keep a complete external backup, copy only included application files and preserve reused files; do not copy package-info or change user data. After restart, online ownership reconciliation or same-version Setup is required. On failure, exit verified instance processes and restore matching application and state; preserve unknown processes and journals.\n'
    else:
        chinese += '当前包不支持手动复制覆盖。请通过宿主更新、Setup 或新的空 Portable 目录使用。\n'
        english += 'This package does not support manual copying. Use the Host update transaction, Setup or a new empty Portable directory.\n'
    included = '\n'.join('- ' + item['path'] for item in recipe['includedFiles'])
    reused = '\n'.join('- ' + item['path'] for item in recipe['reusedFiles']) or '- none / 无'
    tail = '\nIncluded application files / 包含应用文件:\n' + included + '\n\nReused files to preserve / 保留复用文件:\n' + reused + '\n'
    return {GUIDES[0]: (identity + chinese + tail).encode('utf-8'), GUIDES[1]: (identity + english + tail).encode('utf-8')}


if __name__ == "__main__":
    if sys.argv[1:2] == ["build-assets"]:
        assets_main(sys.argv[2:])
    else:
        main()
