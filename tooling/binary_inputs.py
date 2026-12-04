"""Fingerprint application build artifacts used by a native test invocation."""
import json
from pathlib import Path

from source_snapshot import digest, ordinary_path, write_json


PROJECTS = {
    "contracts": ["NexusPipeline.ContractTests"],
    "core": ["NexusPipeline.CoreTests"],
    "windows": ["NexusPipeline.WindowsTests", "OwnedWriter", "NexusPipeline.Host"],
    "windows-secrets": ["NexusPipeline.WindowsTests"],
    "storage": ["NexusPipeline.StorageTests", "OwnedWriter", "NexusPipeline.Host"],
    "storage-checkin": ["NexusPipeline.StorageTests", "OwnedWriter", "NexusPipeline.Host"],
    "storage-wal": ["NexusPipeline.StorageTests", "OwnedWriter", "NexusPipeline.Host"],
    "storage-startup": ["NexusPipeline.StorageTests", "OwnedWriter", "NexusPipeline.Host"],
    "storage-secrets": ["NexusPipeline.StorageTests", "OwnedWriter", "NexusPipeline.Host"],
    "storage-settings": ["NexusPipeline.StorageTests", "OwnedWriter", "NexusPipeline.Host"],
    "storage-config-revisions": ["NexusPipeline.StorageTests", "OwnedWriter", "NexusPipeline.Host"],
    "storage-config-output": ["NexusPipeline.StorageTests", "OwnedWriter", "NexusPipeline.Host"],
    "storage-config-controller": ["NexusPipeline.StorageTests", "OwnedWriter", "NexusPipeline.Host"],
    "storage-config-cross-volume": ["NexusPipeline.StorageTests", "OwnedWriter", "NexusPipeline.Host"],
    "storage-automation": ["NexusPipeline.StorageTests", "OwnedWriter", "NexusPipeline.Host"],
    "storage-judgement": ["NexusPipeline.StorageTests", "OwnedWriter", "NexusPipeline.Host"],
    "storage-file-logs": ["NexusPipeline.StorageTests", "OwnedWriter", "NexusPipeline.Host"],
    "storage-execution": ["NexusPipeline.StorageTests", "OwnedWriter", "NexusPipeline.Host"],
    "storage-provider": ["NexusPipeline.StorageTests", "OwnedWriter", "NexusPipeline.Host"],
    "storage-android": ["NexusPipeline.StorageTests", "OwnedWriter", "NexusPipeline.Host"],
    "host-boundary": ["NexusPipeline.Host"],
    "tooling": ["NexusPipeline.CoreTests"],
}

for projects in PROJECTS.values():
    if "OwnedWriter" in projects:
        projects.append("TargetGame")
for group in ("storage", "storage-execution", "storage-android"):
    PROJECTS[group].append("AndroidTool")
PROJECTS["storage"].extend(["ManagedExtension", "NexusPipeline.Maintenance", "NexusPipeline.Installer", "NexusPipeline.Launcher"])


def read_build_binaries(receipt):
    saved = receipt["binaryManifest"]
    data = Path(saved["path"]).read_bytes()
    if digest(data) != saved["sha256"]:
        raise ValueError("Frozen build artifacts changed")
    return json.loads(data)


def binary_paths(binary_root, projects):
    for project in projects:
        directory = ordinary_path(binary_root / project / "release")
        if not directory.is_dir():
            raise ValueError(f"Missing native suite artifacts: {project}")
        for path in sorted(directory.rglob("*")):
            if path.is_symlink() or path.is_junction():
                raise ValueError("Native suite artifacts contain a reparse point")
            if path.is_file():
                yield path.relative_to(binary_root).as_posix(), path


def capture_binary_inputs(build_root, run_root, group, projects=None, *, verified_records=None):
    binary_root = build_root / "build/bin"
    selected = PROJECTS[group] if projects is None else projects
    files = dict(binary_paths(binary_root, selected))
    if verified_records is None:
        records = [{"path": name, "sizeBytes": path.stat().st_size, "sha256": hash_file(path)}
                   for name, path in files.items()]
    else:
        prefixes = tuple(project + "/release/" for project in selected)
        recorded = {record["path"]: record for record in verified_records
                    if record["path"].startswith(prefixes)}
        if recorded.keys() != files.keys() or any(path.stat().st_size != recorded[name]["sizeBytes"]
                                                  for name, path in files.items()):
            raise ValueError("Native suite artifacts differ from the verified build")
        records = [recorded[name] for name in files]
    manifest = run_root / "application-binary-inputs.json"
    write_json(manifest, {"scope": "Application build artifacts; shared framework and OS identities are recorded separately",
                          "group": group, "projects": selected, "binaryRoot": str(binary_root), "files": records})
    return {"path": str(manifest), "sha256": digest(manifest.read_bytes()), "fileCount": len(records)}, records


def verify_binary_inputs(build_root, records, projects=None):
    selected = sorted({Path(record["path"]).parts[0] for record in records}) if projects is None else projects
    actual = dict(binary_paths(build_root / "build/bin", selected))
    if set(actual) != {record["path"] for record in records}:
        raise ValueError("Application artifact set changed during the native suite")
    for record in records:
        path = actual[record["path"]]
        if path.stat().st_size != record["sizeBytes"] or hash_file(path) != record["sha256"]:
            raise ValueError("Application binary input changed during the native suite")


def hash_file(path):
    import hashlib

    hasher = hashlib.sha256()
    with Path(path).open("rb") as stream:
        while chunk := stream.read(1_048_576):
            hasher.update(chunk)
    return hasher.hexdigest()
