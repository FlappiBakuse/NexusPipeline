"""Assemble the selected, pinned Electron runtime and this source's desktop shell."""
import hashlib
import json
import os
from pathlib import PurePosixPath
import re
import stat
import zipfile
from source_snapshot import write_json
import argparse
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import time
import uuid
from source_snapshot import external_directory, ordinary_path, write_json
import ctypes
from ctypes import wintypes
import tempfile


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
        'apps/desktop/runtime-profile.json', 'apps/desktop/nexuspipeline.ico',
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
            branding.get('producerSha256') == outer_inputs['tooling/desktop_bundle.py'] and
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
    directory = ordinary_path(directory).resolve(strict=True)
    manifest = directory / 'desktop-bundle.json'
    saved, records = existing_bundle(directory, manifest)
    lock = json.loads((root / 'apps/desktop/runtime-lock.json').read_bytes())
    if saved.get('status') != 'PASS' or saved.get('runtime') != lock:
        raise ValueError('Desktop bundle must identify the current pinned runtime')
    branding = saved['branding']
    if (branding['iconSha256'] != sha(root / 'apps/desktop/nexuspipeline.ico') or
            branding['producerSha256'] != sha(root / 'tooling/desktop_bundle.py') or
            branding['executableSha256'] != records['NexusPipeline.Desktop.exe']['sha256']):
        raise ValueError('Desktop branding differs from its product inputs')
    if saved['runtimeIdentity'] != runtime_identity(root, lock, records.values()):
        raise ValueError('Desktop runtime profile identity differs from this source')
    verify_lock(root)
    verify_archive(root, directory / 'resources/app.asar')
    return dict(root=str(directory), manifestSha256=sha(manifest), runtime=lock, files=saved['files'])


def fast_desktop(host, slot, supplied_archive, *, force):
    from build_product import fast_fingerprint, fast_sources
    from ci_check import desktop_archive
    from fast_build import read, stamp
    from orchestrate_build import atomic_json
    lock_path = host / "apps/desktop/runtime-lock.json"
    pin = read(lock_path)
    profile = read_profile(host)
    icon = host / "apps/desktop/nexuspipeline.ico"
    from source_snapshot import digest, ordinary_path
    key = digest(json.dumps([pin, profile, stamp(icon), stamp(Path(__file__))]).encode())
    runtime = slot / "cache/electron" / key
    receipt = runtime / "inventory.json"
    members = read(receipt)
    if members is None or not all(ordinary_path(runtime / name).is_file() for name in members):
        archive = supplied_archive or desktop_archive(host, slot / "cache/downloads")
        if archive.stat().st_size != pin["sizeBytes"] or sha(archive) != pin["sha256"]:
            raise ValueError("Fast Electron archive differs from its pinned runtime")
        payload = runtime_files(archive, profile)
        image = "NexusPipeline.Desktop.exe"
        marker, _ = brand_executable(payload[image][0], icon.read_bytes(), slot / "cache/electron-branding")
        payload[image] = (marker, "electron-runtime")
        for name, (content, _) in payload.items():
            target = ordinary_path(runtime / name)
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(content)
        members = sorted(payload)
        atomic_json(receipt, members)
    source = fast_fingerprint(fast_sources(host, ("apps/desktop", "tooling/desktop-tools"), ("tooling/desktop_bundle.py",)))
    asar_state = slot / "cache/desktop-asar.json"
    prior = read(asar_state) or {}
    app = Path(prior["path"]) if prior.get("source") == source and not force else None
    if app is None or not ordinary_path(app).is_file():
        app, _ = pack_application(host, slot / "cache/desktop-work", slot / "cache/npm")
        atomic_json(asar_state, dict(source=source, path=str(app)))
    files = {"resources/desktop/" + name: runtime / name for name in members}
    files["resources/desktop/resources/app.asar"] = app
    return files


PACK_ASAR = """
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const [modules, source, output, ...extra] = process.argv.slice(1);
if (extra.length || ![modules, source, output].every(value => value && path.isAbsolute(value)))
  throw new Error('Explicit ASAR modules, source and output paths required');
const { createPackage } = await import(pathToFileURL(path.join(modules, '@electron/asar/lib/asar.js')));
await createPackage(source, output);
"""

MAXIMUM_BYTES = 2 * 1024 * 1024


def member_name(name):
    return type(name) is str and re.fullmatch(r'[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+)*', name) is not None


def source_entries(root):
    source = ordinary_path(root / 'apps/desktop')
    entries = {}
    for path in sorted(source.iterdir()):
        if path.name in ('README.md', 'runtime-lock.json', 'runtime-profile.json'):
            continue
        ordinary_path(path)
        if not path.is_file() or not member_name(path.name):
            raise ValueError('Desktop source must contain only declared regular app files')
        entries[path.name] = path.read_bytes()
    if not {'main.cjs', 'package.json'} <= entries.keys() or not 1 <= len(entries) <= 64 or sum(map(len, entries.values())) > MAXIMUM_BYTES:
        raise ValueError('Desktop app source exceeds its bound or lacks an entry')
    return entries


def source_records(entries):
    return [dict(path=name, sizeBytes=len(data), sha256=hashlib.sha256(data).hexdigest()) for name, data in sorted(entries.items())]


def verify_lock(root):
    source = root / 'tooling/desktop-tools'
    package = json.loads((source / 'package.json').read_bytes())
    lock = json.loads((source / 'package-lock.json').read_bytes())
    if (lock.get('lockfileVersion') != 3 or lock.get('name') != package['name'] or
            lock.get('version') != package['version'] or lock['packages']['']['dependencies'] != package['dependencies'] or
            lock['packages']['']['engines'] != package['engines']):
        raise ValueError('Desktop ASAR dependency lock differs from its native pins')


def execute(command, work, environment, run, commands):
    started = time.monotonic()
    log = run / (str(len(commands)) + '.log')
    with log.open('wb') as stream:
        completed = subprocess.run(command, cwd=work, env=environment, stdout=stream, stderr=subprocess.STDOUT, timeout=180)
    commands.append(dict(command=command, exitCode=completed.returncode, elapsedSeconds=time.monotonic() - started, log=str(log)))
    if completed.returncode:
        raise ValueError('Desktop ASAR producer failed: ' + str(log))


def prepare_work(root, work, entries):
    work = external_directory(root, work)
    owner = work / 'workspace.json'
    expected = dict(format='nexus.desktop.archive-work', version=1)
    if work.exists() and any(work.iterdir()) and (not owner.is_file() or json.loads(owner.read_bytes()) != expected):
        raise ValueError('Desktop archive workspace has unknown ownership')
    allowed = {'workspace.json', 'app', 'source-files.json', 'package.json', 'package-lock.json', 'node_modules', 'cache', 'runs'}
    if work.exists() and any(path.name not in allowed for path in work.iterdir()):
        raise ValueError('Desktop archive workspace contains unknown files')
    if not owner.exists():
        write_json(owner, expected)
    app = ordinary_path(work / 'app')
    manifest = ordinary_path(work / 'source-files.json')
    previous = json.loads(manifest.read_bytes()) if manifest.is_file() else []
    actual = []
    for path in sorted(app.iterdir()) if app.exists() else []:
        ordinary_path(path)
        if not path.is_file():
            raise ValueError('Desktop archive source work contains a non-file')
        actual.append(dict(path=path.name, sizeBytes=path.stat().st_size, sha256=hashlib.sha256(path.read_bytes()).hexdigest()))
    if actual != previous:
        raise ValueError('Desktop archive source work files changed or have unknown bytes')
    app.mkdir(exist_ok=True)
    for record in previous:
        ordinary_path(app / record['path'])
        if record['path'] not in entries:
            (app / record['path']).unlink()
    current = source_records(entries)
    if current != previous:
        old = {record['path']: record for record in previous}
        for record in current:
            name = record['path']
            if record != old.get(name):
                (app / name).write_bytes(entries[name])
        write_json(manifest, current)
    for name in ('package.json', 'package-lock.json'):
        target = ordinary_path(work / name)
        data = (root / 'tooling/desktop-tools' / name).read_bytes()
        if not target.exists() or target.read_bytes() != data:
            target.write_bytes(data)
    return work, app


def pack_application(root, work, cache):
    from artifact_lock import artifact_lock
    with artifact_lock(external_directory(root, work)):
        return pack_locked(root, work, cache)


def pack_locked(root, work, cache):
    entries = source_entries(root)
    verify_lock(root)
    work, app = prepare_work(root, work, entries)
    temporary = ordinary_path(work / 'cache/tmp')
    temporary.mkdir(parents=True, exist_ok=True)
    environment = dict(os.environ, TEMP=str(temporary), TMP=str(temporary),
                       npm_config_cache=str(external_directory(root, Path(cache))))
    node = shutil.which('node')
    if not node:
        raise ValueError('Node is required for the desktop archive')
    from web_build import npm_command
    run = work / 'runs' / uuid.uuid4().hex
    run.mkdir(parents=True)
    modules = ordinary_path(work / 'node_modules')
    identity = sha(work / 'package-lock.json')
    cached = ordinary_path(work / 'cache/producer.json')
    prior = json.loads(cached.read_bytes()) if cached.is_file() else {}
    records = source_records(entries)
    inputs = dict(dependencySha256=identity, source=records, producerSha256=sha(Path(__file__)))
    report = dict(inputs, status='FAIL', commands=[])
    try:
        installed = modules / '@electron/asar/package.json'
        if prior.get('dependencySha256') != identity or not installed.is_file():
            execute(npm_command(node, 'ci', '--ignore-scripts', '--no-audit', '--no-fund', '--engine-strict',
                                '--no-bin-links'), work, environment, run, report['commands'])
        pinned = json.loads((work / 'package.json').read_bytes())['dependencies']['@electron/asar']
        if json.loads(ordinary_path(installed).read_bytes()).get('version') != pinned:
            raise ValueError('Installed ASAR producer differs from its locked version')
        archive = run / 'app.asar'
        if all(prior.get(name) == value for name, value in inputs.items()):
            saved = ordinary_path(prior['archive'])
            if saved.is_relative_to(work / 'runs') and saved.is_file():
                archive = saved
        if archive.parent == run:
            execute([node, "--input-type=module", "--eval", PACK_ASAR, "--", str(modules), str(app), str(archive)],
                    work, environment, run, report['commands'])
        verify_archive(root, archive)
        write_json(cached, dict(inputs, archive=str(archive)))
        report.update(status='PASS', archive=str(archive))
        return archive, dict(receipt=str(run / 'receipt.json'), source=records, dependencySha256=identity)
    finally:
        write_json(run / 'receipt.json', report)


def read_archive(path):
    ordinary_path(path)
    if not 16 <= path.stat().st_size <= MAXIMUM_BYTES + 65536:
        raise ValueError('Desktop ASAR exceeds its source bound')
    raw = path.read_bytes()
    size, header_size, payload_size, text_size = struct.unpack_from('<IIII', raw)
    if (size != 4 or not 8 <= header_size <= 65536 or payload_size != header_size - 4 or
            8 + ((text_size + 3) // 4) * 4 != header_size or 8 + header_size > len(raw) or
            any(raw[16 + text_size:8 + header_size])):
        raise ValueError('Desktop ASAR header is invalid')
    def pairs(items):
        value = {}
        for key, item in items:
            if key in value:
                raise ValueError('Desktop ASAR contains duplicate fields')
            value[key] = item
        return value
    header = json.loads(raw[16:16 + text_size].decode('utf-8'), object_pairs_hook=pairs)
    if type(header) is not dict or set(header) != {'files'} or type(header['files']) is not dict or not 1 <= len(header['files']) <= 64:
        raise ValueError('Desktop ASAR source header is invalid')
    data = raw[8 + header_size:]
    result, ranges, folded = {}, set(), set()
    for name, value in header['files'].items():
        if (not member_name(name) or name.casefold() in folded or
                type(value) is not dict or not {'size', 'offset'} <= value.keys() or
                value.keys() - {'size', 'offset', 'integrity', 'executable'} or type(value['size']) is not int or
                type(value['offset']) is not str or re.fullmatch(r'[0-9]+', value['offset']) is None or
                ('executable' in value and type(value['executable']) is not bool)):
            raise ValueError('Desktop ASAR contains an unsupported member')
        offset, size = int(value['offset']), value['size']
        if not 0 <= offset <= len(data) or not 0 <= size <= len(data) - offset:
            raise ValueError('Desktop ASAR member exceeds its data bound')
        result[name] = data[offset:offset + size]
        verify_integrity(value.get('integrity'), result[name])
        ranges.add((offset, offset + size))
        folded.add(name.casefold())
    ordered = sorted(ranges)
    if not ordered or ordered[0][0] != 0 or ordered[-1][1] != len(data) or any(left[1] != right[0] for left, right in zip(ordered, ordered[1:])):
        raise ValueError('Desktop ASAR contains unowned or overlapping data')
    return result


def verify_integrity(value, data):
    if (type(value) is not dict or set(value) != {'algorithm', 'hash', 'blockSize', 'blocks'} or
            value['algorithm'] != 'SHA256' or type(value['blockSize']) is not int or not 1 <= value['blockSize'] <= 2 ** 32):
        raise ValueError('Desktop ASAR member lacks its SHA256 integrity record')
    blocks = [hashlib.sha256(data[index:index + value['blockSize']]).hexdigest() for index in range(0, len(data), value['blockSize'])]
    if value['hash'] != hashlib.sha256(data).hexdigest() or value['blocks'] != blocks:
        raise ValueError('Desktop ASAR member integrity differs from its bytes')


def verify_archive(root, path):
    if read_archive(path) != source_entries(root):
        raise ValueError('Desktop ASAR member bytes differ from this source')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', type=Path, required=True)
    parser.add_argument('--archive', type=Path)
    parser.add_argument('--bundle', type=Path)
    parser.add_argument('--check-lock', action='store_true')
    args = parser.parse_args()
    if args.check_lock:
        verify_lock(args.root)
    elif args.bundle is not None:
        read_desktop_bundle(args.root, args.bundle)
    else:
        if args.archive is None:
            parser.error('--archive is required for verification')
        verify_archive(args.root, args.archive)


def icon_images(data):
    if len(data) < 6 or struct.unpack_from('<HH', data) != (0, 1):
        raise ValueError('Invalid product icon')
    count = struct.unpack_from('<H', data, 4)[0]
    if not 1 <= count <= 64 or len(data) > 4 * 1024 * 1024 or len(data) < 6 + count * 16:
        raise ValueError('Product icon exceeds its bounds')
    images = []
    for index in range(count):
        entry = data[6 + index * 16:22 + index * 16]
        size, offset = struct.unpack_from('<II', entry, 8)
        if not size or offset < 6 + count * 16 or offset + size > len(data):
            raise ValueError('Invalid product icon image')
        images.append((entry[:12], data[offset:offset + size]))
    return images


def brand_executable(executable, icon, work):
    images = icon_images(icon)
    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    kernel.LoadLibraryExW.argtypes = [wintypes.LPCWSTR, wintypes.HANDLE, wintypes.DWORD]
    kernel.LoadLibraryExW.restype = wintypes.HMODULE
    kernel.FreeLibrary.argtypes = [wintypes.HMODULE]
    kernel.BeginUpdateResourceW.argtypes = [wintypes.LPCWSTR, wintypes.BOOL]
    kernel.BeginUpdateResourceW.restype = wintypes.HANDLE
    kernel.UpdateResourceW.argtypes = [wintypes.HANDLE, ctypes.c_void_p, ctypes.c_void_p,
                                       wintypes.WORD, ctypes.c_void_p, wintypes.DWORD]
    kernel.EndUpdateResourceW.argtypes = [wintypes.HANDLE, wintypes.BOOL]
    names_callback = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HMODULE, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_ssize_t)
    language_callback = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HMODULE, ctypes.c_void_p, ctypes.c_void_p, wintypes.WORD, ctypes.c_ssize_t)
    kernel.EnumResourceNamesW.argtypes = [wintypes.HMODULE, ctypes.c_void_p, names_callback, ctypes.c_ssize_t]
    kernel.EnumResourceLanguagesW.argtypes = [wintypes.HMODULE, ctypes.c_void_p, ctypes.c_void_p, language_callback, ctypes.c_ssize_t]
    work.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='icon-', dir=work) as directory:
        target = Path(directory) / 'desktop.exe'
        target.write_bytes(executable)
        module = kernel.LoadLibraryExW(str(target), None, 0x22)
        if not module:
            raise ctypes.WinError(ctypes.get_last_error())
        resources = []

        @language_callback
        def language(_module, kind, name, lang, _parameter):
            resources.append((kind, name if name <= 65535 else ctypes.wstring_at(name), lang))
            return True

        @names_callback
        def named(module, kind, name, _parameter):
            return kernel.EnumResourceLanguagesW(module, kind, name, language, 0)

        try:
            for kind in (3, 14):
                kernel.EnumResourceNamesW(module, kind, named, 0)
        finally:
            kernel.FreeLibrary(module)
        update = kernel.BeginUpdateResourceW(str(target), False)
        if not update:
            raise ctypes.WinError(ctypes.get_last_error())
        committed = False
        try:
            for kind, name, lang in resources:
                resource = ctypes.cast(ctypes.c_wchar_p(name), ctypes.c_void_p) if isinstance(name, str) else name
                if not kernel.UpdateResourceW(update, kind, resource, lang, None, 0):
                    raise ctypes.WinError(ctypes.get_last_error())
            group = struct.pack('<HHH', 0, 1, len(images))
            for index, (entry, image) in enumerate(images, 1):
                data = ctypes.create_string_buffer(image)
                if not kernel.UpdateResourceW(update, 3, index, 0, data, len(image)):
                    raise ctypes.WinError(ctypes.get_last_error())
                group += entry + struct.pack('<H', index)
            data = ctypes.create_string_buffer(group)
            if not kernel.UpdateResourceW(update, 14, 1, 0, data, len(group)):
                raise ctypes.WinError(ctypes.get_last_error())
            if not kernel.EndUpdateResourceW(update, False):
                raise ctypes.WinError(ctypes.get_last_error())
            committed = True
        finally:
            if not committed:
                kernel.EndUpdateResourceW(update, True)
        result = target.read_bytes()
    return result, dict(sourceExecutableSha256=hashlib.sha256(executable).hexdigest(),
                        iconSha256=hashlib.sha256(icon).hexdigest(), executableSha256=hashlib.sha256(result).hexdigest(),
                        producerSha256=hashlib.sha256(Path(__file__).read_bytes()).hexdigest())


if __name__ == '__main__':
    main()
