"""Assemble the selected, pinned Electron runtime and this source's desktop shell."""
import hashlib
import json
import os
from pathlib import PurePosixPath
import re
import stat
import zipfile

from source_snapshot import write_json
from desktop_archive import pack_application, source_entries, source_records, verify_archive, verify_lock
from desktop_branding import brand_executable


def sha(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def safe_name(name):
    value = PurePosixPath(name)
    if not name or not re.fullmatch(r'[A-Za-z0-9_./-]+', name) or value.is_absolute() or value.as_posix() != name:
        raise ValueError('Invalid desktop archive path')
    for part in value.parts:
        if part in ('.', '..') or part.endswith(('.', ' ')) or part.split('.')[0].upper() in {
            'CON', 'PRN', 'AUX', 'NUL', *(f'COM{i}' for i in range(1, 10)), *(f'LPT{i}' for i in range(1, 10))}:
            raise ValueError('Invalid desktop archive component')
    return name


def require_no_links(path):
    for item in (path, *path.parents):
        if item.is_symlink() or item.is_junction():
            raise ValueError('Desktop paths cannot traverse links')


def read_profile(root):
    profile = json.loads((root / 'apps/desktop/runtime-profile.json').read_bytes())
    expected = dict(schemaVersion=1, id='win-x64-en-zh-v1', locales=['en-US', 'zh-CN'], fallbackLocale='en-US', dependencyFiles=[])
    if profile != expected:
        raise ValueError('Unsupported desktop runtime profile')
    return profile


def selected_member(name, profile):
    return not name.startswith('locales/') or name in {f'locales/{locale}.pak' for locale in profile['locales']}


def runtime_identity(root, lock, records):
    profile = read_profile(root)
    files = [dict(path=item['path'], sizeBytes=item['sizeBytes'], sha256=item['sha256'])
             for item in sorted(records, key=lambda item: item['path']) if item['owner'] == 'electron-runtime']
    if ({item['path'] for item in files if item['path'].startswith('locales/')} !=
            {f'locales/{locale}.pak' for locale in profile['locales']} or
            any(item['sizeBytes'] > 256 * 1024 * 1024 for item in files)):
        raise ValueError('Desktop runtime inventory differs from its declared profile')
    profile_hash = hashlib.sha256((root / 'apps/desktop/runtime-profile.json').read_bytes()).hexdigest()
    inventory = dict(schemaVersion=1, electronVersion=lock['version'], electronArchiveSha256=lock['sha256'],
        runtimeProfileId=profile['id'], runtimeProfileSha256=profile_hash, files=files)
    encoded = json.dumps(inventory, sort_keys=True, separators=(',', ':')).encode('utf-8')
    return dict(runtimeProfileId=profile['id'], runtimeProfileSha256=profile_hash,
                runtimeInventorySha256=hashlib.sha256(encoded).hexdigest())


def source_executable_hash(archive):
    with zipfile.ZipFile(archive) as package, package.open('electron.exe') as executable:
        return hashlib.file_digest(executable, 'sha256').hexdigest()


def bundle_desktop(root, archive, output):
    output = output.absolute()
    archive = archive.absolute()
    require_no_links(archive)
    require_no_links(output)
    output = output.resolve()
    root = root.resolve(strict=True)
    if output == root or output in root.parents or root in output.parents:
        raise ValueError('Desktop output must be outside and disjoint from the source tree')
    if output in archive.parents:
        raise ValueError('Runtime input cannot be part of the output')
    source = root / 'apps/desktop'
    lock = json.loads((source / 'runtime-lock.json').read_text(encoding='utf-8'))
    profile = read_profile(root)
    if archive.stat().st_size != lock['sizeBytes'] or sha(archive) != lock['sha256']:
        raise ValueError('Electron archive does not match its pinned runtime')
    outer_inputs = {name: sha(root / name) for name in ('apps/desktop/runtime-lock.json',
        'apps/desktop/runtime-profile.json', 'apps/desktop/nexuspipeline.ico', 'tooling/desktop_branding.py',
        'tooling/desktop_bundle.py')}
    receipt_path = output / 'desktop-bundle.json'
    saved, previous = existing_bundle(output, receipt_path)
    app, application = pack_application(root, output.parent / 'desktop-work',
                                         os.environ.get('npm_config_cache', output.parent / 'cache/npm'))
    data = app.read_bytes()
    asar = dict(path='resources/app.asar', sizeBytes=len(data), sha256=hashlib.sha256(data).hexdigest(), owner='desktop-source')
    executable = previous.get('NexusPipeline.Desktop.exe', {})
    branding = saved.get('branding', {})
    if (saved.get('outerInputs') == outer_inputs and saved.get('status') == 'PASS' and
            saved.get('runtime') == lock and
            branding.get('iconSha256') == outer_inputs['apps/desktop/nexuspipeline.ico'] and
            branding.get('producerSha256') == outer_inputs['tooling/desktop_branding.py'] and
            branding.get('executableSha256') == executable.get('sha256') and
            saved.get('runtimeIdentity') == runtime_identity(root, lock, previous.values()) and
            branding.get('sourceExecutableSha256') == source_executable_hash(archive)):
        expected = {**previous, asar['path']: asar}
        if previous.get(asar['path']) != asar:
            (output / asar['path']).write_bytes(data)
        write_json(receipt_path, {**saved, 'application': application, 'files': [expected[name] for name in sorted(expected)]})
        return dict(status='PASS', output=str(output), files=len(expected), runtimeVersion=lock['version'], reusedRuntime=True)
    files = runtime_files(archive, profile)
    if any(name == 'resources/app.asar' or name.startswith(('resources/app/', 'resources/app.asar.unpacked/')) for name in files):
        raise ValueError('Runtime archive contains product app files')
    files[asar['path']] = (data, 'desktop-source')
    if 'NexusPipeline.Desktop.exe' not in files:
        raise ValueError('Desktop entry is missing')
    branded, branding = brand_executable(files['NexusPipeline.Desktop.exe'][0], (source / 'nexuspipeline.ico').read_bytes(), output.parent / 'desktop-branding')
    files['NexusPipeline.Desktop.exe'] = (branded, 'electron-runtime')
    expected = {name: {'path': name, 'sha256': hashlib.sha256(data).hexdigest(), 'sizeBytes': len(data), 'owner': owner}
                for name, (data, owner) in files.items()}
    runtime = runtime_identity(root, lock, expected.values())
    output.mkdir(parents=True, exist_ok=True)
    for name in previous.keys() - expected.keys():
        (output / name).unlink()
    for name, (data, _owner) in files.items():
        path = output / name
        require_no_links(path)
        path.parent.mkdir(parents=True, exist_ok=True)
        if previous.get(name) != expected[name]:
            path.write_bytes(data)
    write_json(receipt_path, {'format': 'nexus.desktop.bundle', 'version': 1, 'status': 'PASS', 'outerInputs': outer_inputs,
        'runtime': lock, 'runtimeIdentity': runtime, 'branding': branding, 'application': application, 'files': [expected[name] for name in sorted(expected)],
        'scope': 'Pinned Electron shell loading the same embedded Host Web assets as browser mode'})
    return {'status': 'PASS', 'output': str(output), 'files': len(files), 'runtimeVersion': lock['version'], 'reusedRuntime': False}


def runtime_files(archive, profile):
    files = {}
    with zipfile.ZipFile(archive) as package:
        entries = [entry for entry in package.infolist() if not entry.is_dir()]
        if not entries or len(entries) > 512 or sum(entry.file_size for entry in entries) > 1073741824:
            raise ValueError('Electron archive exceeds bundle bounds')
        names = [safe_name(entry.filename) for entry in entries]
        if len(set(name.casefold() for name in names)) != len(names):
            raise ValueError('Duplicate desktop archive paths')
        for entry, name in zip(entries, names):
            kind = stat.S_IFMT(entry.external_attr >> 16)
            if kind not in (0, stat.S_IFREG):
                raise ValueError('Only regular runtime files may be bundled')
            if not selected_member(name, profile):
                continue
            target = 'NexusPipeline.Desktop.exe' if name == 'electron.exe' else name
            files[target] = (package.read(entry), 'electron-runtime')
    return files


def existing_bundle(output, receipt_path):
    saved, previous = {}, {}
    if output.exists() and any(output.iterdir()):
        if not receipt_path.is_file():
            raise ValueError('Existing output has no bundle ownership receipt')
        saved = json.loads(receipt_path.read_text(encoding='utf-8'))
        if saved.get('format') != 'nexus.desktop.bundle' or saved.get('version') != 1:
            raise ValueError('Unknown desktop output format')
        previous = {safe_name(item['path']): item for item in saved['files']}
        actual = set()
        for path in output.rglob('*'):
            require_no_links(path)
            if path.is_file():
                actual.add(path.relative_to(output).as_posix())
        if actual != set(previous) | {'desktop-bundle.json'}:
            raise ValueError('Unknown files in desktop output')
        for name, record in previous.items():
            path = output / name
            require_no_links(path)
            if path.stat().st_size != record['sizeBytes'] or sha(path) != record['sha256']:
                raise ValueError('Changed bytes in desktop output')
    return saved, previous


def read_desktop_bundle(root, directory):
    if not directory.is_absolute() or not directory.is_dir():
        raise ValueError('Desktop bundle must be an explicit existing absolute directory')
    require_no_links(directory)
    directory = directory.resolve(strict=True)
    manifest = directory / 'desktop-bundle.json'
    require_no_links(manifest)
    saved = json.loads(manifest.read_bytes())
    lock = json.loads((root / 'apps/desktop/runtime-lock.json').read_bytes())
    if (saved.get('format') != 'nexus.desktop.bundle' or saved.get('version') != 1 or
            saved.get('status') != 'PASS' or saved.get('runtime') != lock):
        raise ValueError('Desktop bundle must identify the current pinned runtime')
    branding = saved.get('branding', {})
    if (branding.get('iconSha256') != sha(root / 'apps/desktop/nexuspipeline.ico') or
            branding.get('producerSha256') != sha(root / 'tooling/desktop_branding.py') or
            branding.get('executableSha256') != sha(directory / 'NexusPipeline.Desktop.exe')):
        raise ValueError('Desktop branding differs from its product inputs')
    records = saved.get('files')
    if not isinstance(records, list) or not 1 <= len(records) <= 512:
        raise ValueError('Desktop bundle inventory is invalid')
    names = [safe_name(record['path']) for record in records]
    if len(set(name.casefold() for name in names)) != len(names) or sum(item['sizeBytes'] for item in records) > 1073741824:
        raise ValueError('Desktop bundle exceeds its complete inventory bound')
    actual = set()
    for path in directory.rglob('*'):
        require_no_links(path)
        if path.is_file():
            actual.add(path.relative_to(directory).as_posix())
    if actual != set(names) | {'desktop-bundle.json'}:
        raise ValueError('Desktop bundle has unknown or missing files')
    owned = []
    for record in records:
        path = directory / record['path']
        if (record.get('owner') not in ('electron-runtime', 'desktop-source') or
                path.stat().st_size != record['sizeBytes'] or sha(path) != record['sha256']):
            raise ValueError('Desktop bundle bytes differ from their ownership manifest')
        if record['owner'] == 'desktop-source':
            owned.append(record['path'])
    if owned != ['resources/app.asar'] or 'NexusPipeline.Desktop.exe' not in names:
        raise ValueError('Desktop bundle lacks this source archive or the Electron entry')
    if saved.get('runtimeIdentity') != runtime_identity(root, lock, records):
        raise ValueError('Desktop runtime profile identity differs from this source')
    verify_lock(root)
    verify_archive(root, directory / 'resources/app.asar')
    if saved.get('application', {}).get('source') != source_records(source_entries(root)):
        raise ValueError('Desktop source inventory differs from its archive receipt')
    return dict(root=str(directory), manifestSha256=sha(manifest), runtime=lock, files=records)
