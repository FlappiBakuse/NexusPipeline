"""Compile the selected solution closure in an owned external workspace."""
import ast
import json
import os
from pathlib import Path
import subprocess
from uuid import uuid4
import xml.etree.ElementTree as ET
from source_snapshot import hash_file
from contract_codegen import check_source
from source_snapshot import digest, export_source, external_directory, ordinary_path, tree_files, write_json
import re
import shutil
from source_snapshot import digest
from source_snapshot import write_json
from datetime import datetime, timezone
import uuid
from source_snapshot import ALGORITHM, digest, source_files, write_json, external_directory


def build_environment(output):
    env = os.environ.copy()
    cache = output.parent / "cache"
    temporary = cache / "tmp"
    temporary.mkdir(parents=True, exist_ok=True)
    env.update({
        "TEMP": str(temporary), "TMP": str(temporary),
        "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH": "false",
        "DOTNET_NOLOGO": "1", "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
        "DOTNET_CLI_UI_LANGUAGE": "en-US",
        "MSBUILDDISABLENODEREUSE": "1",
    })
    for variable, folder in (("DOTNET_CLI_HOME", "dotnet-home"), ("NUGET_PACKAGES", "nuget"),
                             ("NUGET_HTTP_CACHE_PATH", "nuget-http"), ("NUGET_PLUGINS_CACHE_PATH", "nuget-plugins")):
        env.setdefault(variable, str(cache / folder))
    return env


def update_export(root, output, *, captured):
    return export_source(root, output, None, captured=captured)


def solution_selection(root, projects, destination):
    solution = root / "NexusPipeline.slnx"
    tree = ET.parse(solution)
    entries = {Path(node.attrib["Path"]).stem: node for node in tree.getroot().iter("Project")}
    selected = set(entries) if projects is None else set(projects)
    pending = list(selected)
    while pending:
        name = pending.pop()
        if name not in entries:
            raise ValueError("Unknown solution project: " + name)
        path = root / entries[name].attrib["Path"]
        references = {Path(item.attrib["Include"]).stem for item in ET.parse(path).iter("ProjectReference")}
        pending.extend(references - selected)
        selected.update(references)
    if projects is not None:
        filtered = ET.Element("Solution")
        for name in sorted(entries.keys() & selected):
            ET.SubElement(filtered, "Project", Path=str(root / entries[name].attrib["Path"]))
        ET.ElementTree(filtered).write(destination, encoding="utf-8")
        solution = destination
    return solution, sorted(selected)


def build_product(root, output, profile, projects, *, source, runtime_identifier, jobs):
    output = external_directory(root, output)
    source = source or update_export(root, output, captured=None)
    frozen = Path(source["exportRoot"])
    run_id = uuid4().hex
    run = output / "runs" / run_id
    run.mkdir(parents=True)
    jobs = min(os.cpu_count() or 2, 4) if jobs is None else jobs
    if jobs < 1 or runtime_identifier not in (None, "win-x64"):
        raise ValueError("Invalid compile jobs or runtime identifier")
    solution, selected = solution_selection(frozen, projects, run / "selected.slnx")
    env = build_environment(output)
    sdk = resolve_sdk(frozen, env)
    env = sdk_environment(env, sdk)
    packages = Path(env["NUGET_PACKAGES"])
    properties = [f"-p:NexusArtifactsRoot={output / 'build'}", f"-p:NexusSdkKey={sdk_key(sdk)}",
                  f"-p:NexusPackagesRoot={packages}", f"-p:NexusTestHost={str(profile == 'test').lower()}"]
    receipt = dict(status="FAIL", profile=profile, runId=run_id, source=source, requestedProjects=projects,
                   componentInputs=dict(projectNames=selected, context=dict(dotnet=sdk, runtimeIdentifier=runtime_identifier)),
                   web=None, exitCode=1, compileExitCode=None)
    try:
        if "NexusPipeline.Host" in selected:
            from web_build import build_web
            code = build_web(root, output, update_lock=False, source=source, prepare_only=False)
            receipt["web"] = json.loads((output / "web-receipt.json").read_bytes())
            if code:
                return code
            properties.append(f"-p:NexusWebRoot={receipt['web']['output']}")
        locks = prepare_locks(frozen, selected, run, packages, sdk, env)
        if runtime_identifier:
            runtime_props = run / "native-runtime.props"
            runtime_props.write_text(f"<Project><PropertyGroup><RuntimeIdentifier>{runtime_identifier}</RuntimeIdentifier>"
                                     "</PropertyGroup></Project>\n", encoding="utf-8")
            properties.extend((f"-p:CustomBeforeMicrosoftCommonProps={runtime_props}", "-p:SelfContained=false",
                               "-p:ArtifactsPivots=release", "-p:RestoreLockedMode=true"))
            locks = prepare_native_locks(frozen, solution, selected, run, sdk, env, properties, runtime_identifier, locks)
        command = [sdk["path"], "build", str(solution), "-c", "Release", "--nologo", "--disable-build-servers",
                   f"-m:{jobs}", *properties, *lock_arguments(locks)]
        log = run / "build.log"
        with log.open("wb") as stream:
            code = subprocess.run(command, cwd=frozen, env=env, stdout=stream, stderr=subprocess.STDOUT).returncode
        print(log.read_text(encoding="utf-8", errors="replace"), end="", flush=True)
        receipt.update(compileExitCode=code, exitCode=code, nativeLog=str(log), command=command, restoreLocks=locks)
        names = json.loads(Path(source["sourceManifestPath"]).read_bytes())["files"]
        lint = None if code else check_source(frozen, names)
        receipt["responsibilities"] = dict(lint=dict(status="NOT_RUN" if lint is None else "FAIL" if lint else "PASS"),
            typecheck=dict(status="FAIL" if code else "PASS"), test=dict(status="NOT_RUN"),
            build=dict(status="FAIL" if code else "PASS"))
        if not code and not lint:
            path = run / "build-binaries.json"
            write_json(path, capture_build(output))
            receipt.update(status="PASS", binaryManifest=dict(path=str(path), sha256=hash_file(path)))
        receipt["exitCode"] = code or lint or 0
        return receipt["exitCode"]
    finally:
        for directory in (run, output):
            write_json(directory / "build-receipt.json", receipt)


def capture_build(output):
    root = output / "build/bin"
    return [dict(path=path.relative_to(root).as_posix(), sizeBytes=info.st_size, sha256=hash_file(path))
            for path, info in sorted(tree_files(root, excluded=()))]


def python_inputs(root, entries):
    pending = [root / "tooling" / name for name in entries]
    visited = set()
    while pending:
        path = pending.pop()
        if path in visited:
            continue
        visited.add(path)
        tree = ast.parse(path.read_text(encoding="utf-8"))
        for node in ast.walk(tree):
            names = [item.name for item in node.names] if isinstance(node, ast.Import) else \
                [node.module] if isinstance(node, ast.ImportFrom) and node.module else []
            for name in names:
                candidate = root / "tooling" / (name.split('.')[0] + ".py")
                if candidate.is_file():
                    pending.append(candidate)
    return visited

BUILD_ROOT_FILES = ("global.json", "NuGet.Config", "Directory.Build.props", "Directory.Build.targets",
                    "Directory.Packages.props", ".editorconfig", ".globalconfig")
HOST_FIXTURES = ("tests/fixtures/InstallerTestPaths.cs", "tests/fixtures/HostUpdateTrust.cs",
                 "tests/fixtures/ExtensionTestTrust.cs")
IGNORED_SOURCE = {"bin", "obj", "dist", "node_modules", ".git"}


def fast_sources(root, directories, additional):
    return {path.relative_to(root).as_posix(): (path, [info.st_mtime_ns, info.st_size])
            for directory in (ordinary_path(root / name) for name in directories) if directory.is_dir()
            for path, info in tree_files(directory, excluded=IGNORED_SOURCE)} | {
                name: (root / name, [path.stat().st_mtime_ns, path.stat().st_size]) for name in additional if (path := ordinary_path(root / name)).is_file()}


def fast_fingerprint(files):
    return digest(json.dumps([(name, item[1]) for name, item in sorted(files.items())]).encode())


def fast_managed(host, work, env, sdk, jobs, previous, *, force):
    from fast_build import command, stamp
    candidates = {
        "Host": (("apps/host", "src", "sdk/dotnet", "contracts/schemas"), HOST_FIXTURES),
        "Launcher": (("apps/launcher",), ()),
    }
    state, binaries, runs = {}, {}, []
    for name, (folders, fixtures) in candidates.items():
        project = host / "apps" / name.lower() / f"NexusPipeline.{name}.csproj"
        paths_by_name = fast_sources(host, folders, (*BUILD_ROOT_FILES, *fixtures, "apps/desktop/nexuspipeline.ico"))
        identity = digest(json.dumps((fast_fingerprint(paths_by_name), sdk, stamp(Path(__file__)))).encode())
        binary = work / name / "bin"
        locks = work / name / "locks"
        executable = binary / f"NexusPipeline.{name}.exe"
        if force or identity != previous.get(name) or not executable.is_file():
            locks.mkdir(parents=True, exist_ok=True)
            command([sdk["path"], "build", str(project), "-c", "Release", "-r", "win-x64", "--no-self-contained", "--nologo",
                     f"-m:{jobs}", "--output", str(binary), f"-p:NexusArtifactsRoot={work / name / 'artifacts'}",
                     f"-p:NexusLockOutputRoot={locks}", "-p:RestoreLockedMode=false",
                     f"-p:NexusPackagesRoot={env['NUGET_PACKAGES']}", "-p:NexusTestHost=true", "-p:NexusFastBuild=true",
                     "-p:NexusRequireAdministrator=true", "-p:PublishSingleFile=false", "-p:PublishReadyToRun=false"],
                    host, env, work / name / "build.log")
            runs.append(name)
        state[name], binaries[name] = identity, binary
    return binaries, state, runs


SDK_PROPS = 'Microsoft.NETCoreSdk.BundledVersions.props'
VSTEST = 'vstest.console.dll'
SDK_FILES = (SDK_PROPS, 'MSBuild.dll', 'Roslyn/bincore/Microsoft.CodeAnalysis.CSharp.dll', VSTEST)


def sdk_output(host, argument, root, environment):
    result = subprocess.run([str(host), argument], cwd=root,
                            env={**environment, 'DOTNET_ADD_GLOBAL_TOOLS_TO_PATH': 'false'}, capture_output=True,
                            encoding='utf-8', errors='replace', timeout=30)
    if result.returncode:
        raise ValueError(f'.NET SDK resolution failed: {(result.stderr or result.stdout).strip()}')
    return result.stdout.strip()


def resolve_sdk(root, environment, *, metadata_only=False):
    environment = os.environ if environment is None else environment
    search = next((value for key, value in environment.items() if key.upper() == 'PATH'), '')
    executable = shutil.which('dotnet', path=search)
    if executable is None:
        raise ValueError('A stable .NET 10.0 SDK is required')
    host = Path(executable).resolve(strict=True)
    version = sdk_output(host, '--version', root, environment)
    if re.fullmatch(r'10\.0\.[1-9][0-9]{2,}', version) is None:
        raise ValueError(f'Expected a stable .NET 10.0 SDK, resolved {version!r}')
    installed = sdk_output(host, '--list-sdks', root, environment)
    roots = [line[len(version) + 2:-1] for line in installed.splitlines()
             if line.startswith(version + ' [') and line.endswith(']')]
    if len(roots) != 1:
        raise ValueError(f'Resolved .NET SDK {version} must identify one installed SDK directory')
    directory = (Path(roots[0]) / version).resolve(strict=True)
    if metadata_only:
        def stamp(path):
            info = path.stat()
            return [info.st_mtime_ns, info.st_size]

        return {'executable': 'dotnet', 'path': str(host), 'stamp': stamp(host), 'version': version,
                'directory': str(directory), 'tools': {name: stamp(directory / name) for name in SDK_FILES}}
    return {'executable': 'dotnet', 'path': str(host), 'sha256': hash_file(host), 'version': version,
            'directory': str(directory), 'tools': {name: hash_file(directory / name) for name in SDK_FILES}}


def sdk_key(sdk):
    return sdk['version'] + '-' + digest(json.dumps(sdk, sort_keys=True).encode())[:16]


def sdk_environment(environment, sdk):
    # Generated solutions and consumer projects can live outside the policy's source root.
    return {**environment, 'MSBuildSDKsPath': str(Path(sdk['directory']) / 'Sdks')}


LINKER = 'Microsoft.NET.ILLink.Tasks'
ENTRY_FIELDS = {'type', 'requested', 'resolved', 'contentHash'}


def linker_version(sdk):
    props = ET.parse(Path(sdk['directory']) / SDK_PROPS)
    versions = [pack.get('ILLinkPackVersion', '') for pack in props.findall('.//KnownILLinkPack')
                if pack.get('Include') == LINKER and pack.get('TargetFramework') == 'net10.0']
    if len(versions) != 1 or re.fullmatch(r'10\.0\.[0-9]+', versions[0]) is None:
        raise ValueError('The resolved SDK does not declare one stable net10.0 ILLink pack')
    return versions[0]


def tool_hash(root, work, cache, sdk, env, version):
    work.mkdir()
    project = work / 'Linker.csproj'
    lock = work / 'packages.lock.json'
    project.write_text(f'<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework>'
                       f'</PropertyGroup><ItemGroup><PackageReference Include="{LINKER}" Version="[{version}]" />'
                       '</ItemGroup></Project>\n', encoding='utf-8', newline='\n')
    command = [sdk['path'], 'restore', str(project), '--configfile', str(root / 'NuGet.Config'), '--nologo',
               '--disable-build-servers', '-m:1', '-p:ImportDirectoryBuildProps=false', '-p:ImportDirectoryBuildTargets=false',
               '-p:RestorePackagesWithLockFile=true', f'-p:RestorePackagesPath={cache}', f'-p:NuGetLockFilePath={lock}']
    log = work / 'restore.log'
    with log.open('wb') as stream:
        result = subprocess.run(command, cwd=root, env=env, stdout=stream, stderr=subprocess.STDOUT)
    if result.returncode:
        raise ValueError(f'SDK ILLink restore failed: {log}')
    dependencies = json.loads(lock.read_bytes())['dependencies']
    graph = dependencies.get('net10.0', {})
    entry = graph.get(LINKER, {})
    if (set(dependencies) != {'net10.0'} or set(graph) != {LINKER} or set(entry) != ENTRY_FIELDS or
            entry['type'] != 'Direct' or entry['resolved'] != version or
            re.fullmatch(r'[A-Za-z0-9+/]{86}==', entry['contentHash']) is None):
        raise ValueError('Unexpected dependency graph for the SDK ILLink pack')
    return entry['contentHash']


def linker_entries(document):
    return [graph[LINKER] for graph in document['dependencies'].values() if LINKER in graph]


def project_locks(root, projects):
    paths = [root / node.attrib['Path'] for node in ET.parse(root / 'NexusPipeline.slnx').findall('Project')]
    return {path.stem + '.packages.lock.json': (path.parent / 'packages.lock.json').read_bytes()
            for path in paths if path.stem in projects and (path.parent / 'packages.lock.json').is_file()}


def prepare_locks(root, projects, run, cache, sdk, env):
    baselines = project_locks(root, projects)
    documents = {name: json.loads(data) for name, data in baselines.items()}
    entries = [entry for document in documents.values() for entry in linker_entries(document)]
    if not entries:
        return None
    version = linker_version(sdk)
    if any(set(entry) != ENTRY_FIELDS or entry['type'] != 'Direct' or
           entry['requested'] != f'[{entry["resolved"]}, )' for entry in entries):
        raise ValueError('An application lock has an unexpected ILLink entry')
    if all(entry['resolved'] == version for entry in entries):
        return None
    content_hash = tool_hash(root, run / 'il-link', cache, sdk, env, version)
    directory = run / 'locks' / sdk_key(sdk)
    directory.mkdir(parents=True)
    for name, document in documents.items():
        destination = directory / name
        tool_entries = linker_entries(document)
        if tool_entries:
            for entry in tool_entries:
                entry.update(requested=f'[{version}, )', resolved=version, contentHash=content_hash)
            write_json(destination, document)
        else:
            destination.write_bytes(baselines[name])
    return {'directory': str(directory), 'files': {name: hash_file(directory / name) for name in baselines}}


def verify_native_lock(original, selected, runtime_identifier):
    baseline = original['dependencies']
    current = selected['dependencies']
    if original != {**selected, 'dependencies': {key: current.get(key) for key in baseline}}:
        raise ValueError('Native test restore changed an existing dependency graph')
    if any(framework + '/' + runtime_identifier not in current for framework in baseline if '/' not in framework):
        raise ValueError('Native test restore is missing a requested runtime graph')
    for key in current.keys() - baseline.keys():
        framework, _, rid = key.partition('/')
        if rid != runtime_identifier or framework not in baseline or any(
                baseline[framework].get(name) != value for name, value in current[key].items()):
            raise ValueError('Native test restore introduced an unlocked runtime dependency')


def prepare_native_locks(root, solution, projects, run, sdk, env, properties, runtime_identifier, locks):
    lock_arguments(locks)
    baselines = project_locks(root, projects)
    if set(baselines) != {name + '.packages.lock.json' for name in projects}:
        raise ValueError('Each native test project requires a committed dependency lock')
    if locks is not None:
        baselines = {name: (Path(locks['directory']) / name).read_bytes() for name in baselines}
    directory = run / 'native-locks'
    directory.mkdir()
    for name, data in baselines.items():
        (directory / name).write_bytes(data)
    log = run / 'native-lock-restore.log'
    command = [sdk['path'], 'restore', str(solution), '--nologo', '--disable-build-servers', '-m:1', *properties,
               '-p:Configuration=Release', f'-p:NexusLockOutputRoot={directory}', '-p:RestoreLockedMode=false',
               '-p:RestoreForceEvaluate=true']
    with log.open('wb') as stream:
        completed = subprocess.run(command, cwd=root, env=env, stdout=stream, stderr=subprocess.STDOUT)
    if completed.returncode:
        raise ValueError(f'Native test lock derivation failed: {log}')
    if {path.name for path in directory.iterdir()} != baselines.keys():
        raise ValueError('Native test restore changed the lock file set')
    for name, baseline in baselines.items():
        verify_native_lock(json.loads(baseline), json.loads((directory / name).read_bytes()), runtime_identifier)
    return {'directory': str(directory), 'files': {name: hash_file(directory / name) for name in baselines}}


def lock_arguments(locks):
    if locks is None:
        return []
    directory = Path(locks['directory'])
    files = {path.name: hash_file(path) for path in directory.iterdir() if path.is_file()}
    if files != locks['files']:
        raise ValueError('Derived SDK restore locks changed')
    return [f'-p:NexusLockOutputRoot={directory}']


def update_locks(root, build_root, projects):
    output = external_directory(root, build_root)
    source = update_export(root, output, captured=None)
    run = output / "dependency-runs" / (datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%S") + "-" + uuid.uuid4().hex[:8])
    locks = run / "locks"
    locks.mkdir(parents=True)
    frozen = Path(source['exportRoot'])
    env = build_environment(output)
    sdk = resolve_sdk(frozen, env)
    solution, selected = solution_selection(frozen, projects, run / 'selected.slnx')
    command = [sdk['path'], "restore", str(solution),
               "--force-evaluate", "--disable-parallel", "--disable-build-servers", "-m:1", "--nologo", "-p:RestoreLockedMode=false",
               f"-p:NexusLockOutputRoot={locks}", f"-p:NexusArtifactsRoot={run / 'build'}",
               f"-p:NexusPackagesRoot={output.parent / 'cache/nuget'}", "-p:NexusTestHost=true"]
    process = subprocess.run(command, cwd=frozen, env=sdk_environment(env, sdk),
                             stdout=subprocess.PIPE, stderr=subprocess.STDOUT, encoding="utf-8", errors="replace")
    (run / "restore.log").write_bytes(process.stdout.encode())
    print(process.stdout, flush=True)
    receipt = {"status": "FAIL", "command": command, "exitCode": process.returncode, "source": source, "dotnet": sdk,
               "nativeLog": str(run / "restore.log"), "importedLocks": []}
    write_json(run / "receipt.json", receipt)
    if process.returncode:
        return process.returncode
    current = (json.dumps({"manifestAlgorithm": ALGORITHM, "files": source_files(root, contents=None)}, ensure_ascii=False, indent=2) + "\n").encode()
    if digest(current) != source["sourceSnapshotHash"]:
        raise ValueError("Author source changed during dependency resolution")
    pending = []
    for project in sorted(root.rglob("*.csproj")):
        if selected is not None and project.stem not in selected:
            continue
        generated = locks / (project.stem + ".packages.lock.json")
        raw = generated.read_bytes()
        value = json.loads(raw.decode("utf-8-sig"))
        if not value.get("dependencies"):
            raise ValueError(f"Missing resolved dependency graph: {project}")
        normalized = (raw.decode("utf-8-sig").replace("\r\n", "\n").rstrip("\n") + "\n").encode()
        path = project.parent / "packages.lock.json"
        pending.append((path, normalized))
        receipt["importedLocks"].append({"path": path.relative_to(root).as_posix(), "nativeSha256": digest(raw),
                                        "sourceSha256": digest(normalized), "nativePath": str(generated)})
    for path, data in pending:
        path.write_bytes(data)
    receipt["status"] = "PASS_DEPENDENCY_RESOLUTION_ONLY"
    write_json(run / "receipt.json", receipt)
    print(str(run / "receipt.json"), flush=True)
    return 0
