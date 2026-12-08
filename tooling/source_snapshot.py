"""Capture a single manifest for an externally owned source export."""
import hashlib
import json
import os
import shutil
import stat
import subprocess
from git_source import clean_commit, git_identity
from pathlib import Path


ALGORITHM = "nexus-source-manifest-sha256-v1-lf"


def write_json(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes((json.dumps(value, ensure_ascii=False, indent=2) + "\n").encode("utf-8"))


def digest(data):
    return hashlib.sha256(data).hexdigest()


def ordinary_path(path):
    path = Path(path)
    if not path.is_absolute():
        raise ValueError("An explicit absolute path is required")
    for item in (path, *path.parents):
        try:
            info = item.lstat()
        except (FileNotFoundError, NotADirectoryError):
            continue
        if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise ValueError("Paths cannot traverse a link or reparse point")
    return path


def tree_files(root, *, excluded):
    with os.scandir(root) as entries:
        for entry in entries:
            info = entry.stat(follow_symlinks=False)
            if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
                raise ValueError("File inventory crosses a link: " + entry.path)
            if stat.S_ISDIR(info.st_mode):
                if entry.name not in excluded:
                    yield from tree_files(entry.path, excluded=excluded)
            elif stat.S_ISREG(info.st_mode):
                yield Path(entry.path), info
            else:
                raise ValueError("File inventory contains a non-file: " + entry.path)


def external_directory(root, output):
    source = ordinary_path(root).resolve(strict=True)
    target = ordinary_path(output).resolve()
    def key(value):
        slash = chr(92)
        prefix = slash * 2 + "?" + slash
        name = str(value)
        return Path(slash * 2 + name[8:] if name.startswith(prefix + "UNC" + slash) else name.removeprefix(prefix))

    source_key, target_key = key(source), key(target)
    if source_key.is_relative_to(target_key) or target_key.is_relative_to(source_key):
        raise ValueError("Output must be outside and disjoint from the source tree")
    return target


def external_output(root, output):
    target = external_directory(root, output)
    if target.exists() and any(target.iterdir()):
        raise ValueError("Output must be a new or empty directory; existing bytes are preserved")
    return target


def sync_owned_files(directory, files, before):
    from desktop_bundle import safe_name
    for name in set(before) - files.keys():
        path = ordinary_path(directory / safe_name(name))
        path.unlink(missing_ok=True)
        for parent in path.parents:
            if parent == directory or not parent.is_dir() or any(parent.iterdir()):
                break
            parent.rmdir()
    for name, source in files.items():
        target = ordinary_path(directory / safe_name(name))
        current = target.stat() if target.is_file() else None
        incoming = source.stat()
        if current and (current.st_mtime_ns, current.st_size) == (incoming.st_mtime_ns, incoming.st_size):
            continue
        target.parent.mkdir(parents=True, exist_ok=True)
        temporary = ordinary_path(target.with_name(target.name + ".pending"))
        try:
            shutil.copy2(source, temporary)
            temporary.replace(target)
        finally:
            temporary.unlink(missing_ok=True)


def source_paths(root):
    result = subprocess.run(
        ["git", "-C", str(root), "ls-files", "--cached", "--others", "--exclude-standard", "-z"],
        check=True, capture_output=True,
    )
    paths = set(result.stdout.decode("utf-8").split("\0")) - {""}
    deleted = subprocess.run(["git", "-C", str(root), "ls-files", "--deleted", "-z"],
                             check=True, capture_output=True)
    paths.difference_update(deleted.stdout.decode("utf-8").split("\0"))
    folded = set()
    for relative in sorted(paths, key=lambda name: name.encode("utf-8")):
        path = ordinary_path(root / relative)
        if not path.is_file() or relative.casefold() in folded:
            raise ValueError(f"Missing or case-colliding source file: {relative}")
        folded.add(relative.casefold())
        yield relative, path
    if not folded:
        raise ValueError("A source snapshot cannot be empty")


def source_files(root, *, contents):
    records = []
    for relative, path in source_paths(root):
        data = path.read_bytes()
        if contents is not None:
            contents[relative] = data
        records.append({"path": relative, "sizeBytes": len(data), "sha256": digest(data), "mode": "100644"})
    return sorted(records, key=lambda record: record["path"].encode("utf-8"))


def manifest_records(receipt):
    data = ordinary_path(receipt["sourceManifestPath"]).read_bytes()
    if digest(data) != receipt["sourceSnapshotHash"]:
        raise ValueError("Source manifest changed")
    return json.loads(data)["files"]


def verify_export(root, records):
    expected = {row["path"]: row for row in records}
    actual = {path.relative_to(root).as_posix(): path for path, _ in tree_files(root, excluded=())}
    if actual.keys() != expected.keys():
        raise ValueError("Export contains missing or unowned files")
    for name, path in actual.items():
        data = path.read_bytes()
        if len(data) != expected[name]["sizeBytes"] or digest(data) != expected[name]["sha256"]:
            raise ValueError(f"Export source bytes changed: {name}")


def export_source(root, output, git_commit, *, captured):
    root = ordinary_path(root).resolve(strict=True)
    output = external_directory(root, output)
    exported, receipt_path = output / "source", output / "source-receipt.json"
    before = {}
    if receipt_path.exists():
        previous = json.loads(ordinary_path(receipt_path).read_bytes())
        if Path(previous["exportRoot"]) != exported:
            raise ValueError("Source slot ownership differs from its receipt")
        old = manifest_records(previous)
        verify_export(exported, old)
        before = {row["path"]: row for row in old}
    elif output.exists() and any(output.iterdir()):
        raise ValueError("Source export requires a new or owned output")
    if captured is None:
        contents = {}
        records = source_files(root, contents=contents)
    else:
        records, contents = captured
    identity = (git_identity(root, git_commit, records) if git_commit is not None else
                dict(sourceMode="local-uncommitted", sourceCommit=None, sourceTree=None))
    exported.mkdir(parents=True, exist_ok=True)
    for row in records:
        name = row["path"]
        if before.pop(name, None) != row:
            path = ordinary_path(exported / name)
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(contents[name])
    for name in before:
        (exported / name).unlink()
    manifest = (json.dumps(dict(manifestAlgorithm=ALGORITHM, files=records), ensure_ascii=False, indent=2) + "\n").encode()
    fingerprint = digest(manifest)
    manifest_path = ordinary_path(output / "source-manifests" / (fingerprint + ".json"))
    manifest_path.parent.mkdir(exist_ok=True)
    if manifest_path.exists() and manifest_path.read_bytes() != manifest:
        raise ValueError("Source manifest bytes changed")
    if not manifest_path.exists():
        manifest_path.write_bytes(manifest)
    head = subprocess.run(["git", "-C", str(root), "rev-parse", "HEAD"], capture_output=True, text=True)
    status = subprocess.check_output(["git", "-C", str(root), "status", "--porcelain=v1"])
    if git_commit is not None and clean_commit(root, git_commit) != identity["sourceTree"]:
        raise ValueError("Git source changed during export")
    receipt = dict(identity, referenceHead=head.stdout.strip() or None, hasUncommittedChanges=bool(status),
                   manifestAlgorithm=ALGORITHM, sourceSnapshotHash=fingerprint, sourceManifestPath=str(manifest_path),
                   exportRoot=str(exported), fileCount=len(records))
    write_json(receipt_path, receipt)
    return receipt


def hash_file(path):
    import hashlib

    hasher = hashlib.sha256()
    with Path(path).open("rb") as stream:
        while chunk := stream.read(1_048_576):
            hasher.update(chunk)
    return hasher.hexdigest()


def read_build_binaries(receipt):
    saved = receipt["binaryManifest"]
    data = Path(saved["path"]).read_bytes()
    if digest(data) != saved["sha256"]:
        raise ValueError("Frozen build artifacts changed")
    return json.loads(data)
