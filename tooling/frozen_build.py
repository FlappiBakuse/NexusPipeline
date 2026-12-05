"""Reuse one successful test build only while its source and binary bytes match."""
import json
from pathlib import Path

from binary_inputs import hash_file, read_build_binaries, PROJECTS
from source_snapshot import digest, write_json
from build_inputs import solution_inputs, web_inputs, project_inputs
from sdk_locks import lock_arguments


def compile_receipt(output, component, profile, *, project_components):
    path = output / "build-receipt.json"
    if not path.is_file() or (component is not None and component.get("conservativeReasons")):
        return None
    receipt = json.loads(path.read_bytes())
    if receipt.get("status") != "PASS" or receipt.get("profile") != profile:
        return None
    previous = receipt.get("componentInputs", {})
    if component is None or previous != component:
        if project_components is None:
            return None
        covered = set(previous.get("projectNames", ()))
        if component is not None and not set(component["projectNames"]).issubset(covered):
            return None
        current = project_components()
        prior_projects = receipt.get("projectInputs", {})
        if not current or any(name not in covered or inputs.get("conservativeReasons") or
                not set(inputs["projectNames"]).issubset(covered) or prior_projects.get(name) != inputs
                for name, inputs in current.items()):
            return None
    lock_arguments(receipt.get('restoreLocks'))
    if read_build_binaries(receipt) != capture_build(output):
        raise ValueError("Frozen build artifacts changed")
    original = output / "runs" / receipt["runId"] / "build-receipt.json"
    if original.read_bytes() != path.read_bytes():
        raise ValueError("Original build evidence changed")
    return {"path": str(original), "sha256": digest(original.read_bytes())}


def capture_build(output):
    directory = output / "build/bin"
    records = []
    for path in sorted(directory.rglob("*")):
        if path.is_symlink() or path.is_junction():
            raise ValueError("Build artifacts contain a reparse point")
        if path.is_file():
            records.append({"path": path.relative_to(directory).as_posix(),
                            "sizeBytes": path.stat().st_size, "sha256": hash_file(path)})
    if not records:
        raise ValueError("A reusable build must contain binaries")
    return records


def reuse_build(root, output, group, projects, *, verified_source, runtime_identifier):
    receipt_path = output / "build-receipt.json"
    if not receipt_path.exists():
        return False
    receipt = json.loads(receipt_path.read_bytes())
    if receipt.get("status") != "PASS" or receipt.get("profile") != "test" or "binaryManifest" not in receipt:
        return False
    source = receipt["source"]
    manifest = Path(source["sourceManifestPath"])
    data = manifest.read_bytes()
    if digest(data) != source["sourceSnapshotHash"]:
        raise ValueError("Frozen source manifest changed")
    from build_product import build_environment
    env = build_environment(output)
    previous = receipt.get("componentInputs", {})
    current_records, verified_files = None, None
    input_root = root
    if verified_source is not None:
        current_manifest = Path(verified_source["sourceManifestPath"]).read_bytes()
        if digest(current_manifest) != verified_source["sourceSnapshotHash"]:
            raise ValueError("Current source owner manifest changed")
        current_records = json.loads(current_manifest)["files"]
        verified_files = {record["path"]: (record["sizeBytes"], record["sha256"]) for record in current_records}
        input_root = Path(verified_source["exportRoot"])
    selected = projects if projects is not None else PROJECTS.get(group) if group else None
    if selected:
        def selected_components():
            return project_inputs(input_root, "test", env, selected,
                                  web_inputs(input_root, env, verified_files=verified_files)["sha256"],
                                  previous.get("webArtifacts"), current_records, verified_files=verified_files,
                                  runtime_identifier=runtime_identifier, sdk=None)

        reusable = compile_receipt(output, None, "test", project_components=selected_components)
    else:
        component = solution_inputs(input_root, "test", env, source_records=current_records,
                                    verified_files=verified_files, runtime_identifier=runtime_identifier, projects=None, sdk=None)
        component.update(webInputs=web_inputs(input_root, env, verified_files=verified_files)["sha256"],
                         webArtifacts=previous.get("webArtifacts"))
        reusable = compile_receipt(output, component, "test", project_components=None)
    if reusable is None:
        return False
    if verified_source is not None:
        return True
    current = json.loads((output / "source-receipt.json").read_bytes())
    current_manifest = Path(current["sourceManifestPath"])
    if digest(current_manifest.read_bytes()) != current["sourceSnapshotHash"]:
        raise ValueError("Current source owner manifest changed")
    expected = json.loads(current_manifest.read_bytes())["files"]
    exported = Path(current["exportRoot"])
    actual = {path.relative_to(exported).as_posix() for path in exported.rglob("*") if path.is_file()}
    if actual != {record["path"] for record in expected}:
        raise ValueError("Frozen source export set changed")
    for record in expected:
        path = exported / record["path"]
        if path.is_symlink() or path.is_junction() or hash_file(path) != record["sha256"]:
            raise ValueError("Frozen source export changed")
    return True


def save_build(output, run_root):
    path = run_root / "build-binaries.json"
    write_json(path, capture_build(output))
    return {"path": str(path), "sha256": digest(path.read_bytes())}
