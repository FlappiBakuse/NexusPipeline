"""Guard the repository's declared versions against the trusted Git policy."""
import argparse
import ast
import configparser
from functools import cache
from hashlib import sha256
import json
import os
from pathlib import Path
import re
import subprocess
import sys
from xml.etree import ElementTree

POLICY = "tooling/version-policy.json"
ENGINE = "tooling/version_guard.py"
WORKFLOW = ".github/workflows/ci.yml"
EXTENSION = re.compile(r"plugins/(?:managed|specialized)/[^/]+/extension\.json")
EXTENSION_KINDS = {"managed": "managed-code", "specialized": "data-specialized"}
SDK_REFERENCE = "NexusPipeline.Extensibility"
VERIFY_COMMAND = "python -B tooling/version_guard.py --mode working-tree"


def git(root, *args, optional=False):
    result = subprocess.run(["git", "-C", str(root), *args], capture_output=True)
    if result.returncode and not optional:
        raise ValueError(result.stderr.decode("utf-8", errors="replace").strip())
    return result.stdout if result.returncode == 0 else None


class GitView:
    def __init__(self, root, revision=None):
        self.root, self.revision = root, revision

    @cache
    def read(self, path):
        if self.revision is None:
            file = self.root / path
            return file.read_bytes() if file.is_file() else None
        return git(self.root, "show", self.revision + ("" if self.revision == ":" else ":") + path, optional=True)

    def paths(self):
        if self.revision is None:
            files = git(self.root, "ls-files", "-z", "--cached", "--others", "--exclude-standard").decode().split("\0")
            deleted = git(self.root, "ls-files", "-z", "--deleted").decode().split("\0")
            return set(files) - set(deleted)
        args = ("ls-files", "-z", "--cached") if self.revision == ":" else ("ls-tree", "-rz", "--name-only", self.revision)
        return set(git(self.root, *args).decode().split("\0")) - {""}


def anchor_label(anchor):
    if "json" in anchor:
        return ".".join(anchor["json"])
    if "xml" in anchor:
        return "/".join(anchor["xml"]) + ("/@" + anchor["attribute"] if "attribute" in anchor else "")
    if "ini" in anchor:
        section, key = anchor["ini"]
        return f"[{section}] {key}"
    return anchor["constant"]


def declaration_fix(policy, path, name, old, anchor):
    if name == "extension-manifest":
        return (f"在 {path} 补齐合法 JSON 对象，声明 extensionId、kind、artifactName、packageVersion 和 "
                "minHostVersion。插件含前端时补齐 frontend.sdkVersion。版本值使用当前策略对应值。")
    if name == "managed-entry-project":
        versions = policy["versions"]
        return (f"在 {path} 根目录保留恰好一个入口 .csproj，在 PropertyGroup 中声明 "
                f'<Version>{versions["package"]}</Version>，并在 ItemGroup 中声明 '
                f'<PackageReference Include="{SDK_REFERENCE}" Version="[{versions["sdk"]}]" />。')
    return f"在 {path} 补齐唯一的 {anchor_label(anchor)} 声明（{name}），填入当前策略值 {old!r}。"


def owner_fix(path, name, old, anchor):
    if anchor is not None:
        return f"合并 {path} 中重复的 {anchor_label(anchor)} 声明（{name}），仅保留一个值为 {old!r} 的声明。"
    if name == "managed-entry-project":
        return f"核对 {path} 下的入口项目，只在插件根目录保留一个入口 .csproj，worker 项目放入 worker/。"
    if name in {"extensionId", "kind"} and old is not None:
        return (f"将 {path} 的 {name} 对齐到 {old!r}。plugins/<managed|specialized>/<id> 的 <id> 对应 "
                "extensionId，managed 对应 managed-code，specialized 对应 data-specialized。")
    if name in {"extensionId", "artifactName"}:
        return (f"检查 {path} 的 {name}，填写非空且在全部插件中忽略大小写仍唯一的值。"
                "修改 extensionId 时同步对齐插件目录名。")
    return (f"核对 {path} 是否属于当前策略登记的插件清单。移除误放的清单，"
            "或请维护者批准后登记真实的插件归属。")


def guidance(policy, code, path, name, old, anchor, policy_only):
    if code == "VERSION_CHANGE_REQUIRES_APPROVAL":
        return ("当前未发布版本须原地维护。确需升版时暂停工作并向用户申请明确授权。",
                "禁止私改 tooling/version-policy.json、禁用守卫或改用其他基线掩盖版本变更。",
                [f"在 {path} 将 {anchor_label(anchor)}（{name}）恢复为原值 {old!r}。",
                 "如确需升版，暂停并向用户说明位点、原因和影响范围，取得明确授权后继续。"])
    if code == "VERSION_POLICY_CHANGED":
        instruction = ("Use a maintainer-approved external ticket for the policy bytes in this view "
                       "and the current HEAD. The ticket cannot change repository, cycle or versions."
                       if policy_only else "受保护的版本守卫文件发生变更，须取得维护者的外部审批票据。")
        return (instruction, "禁止私改 tooling/version-policy.json、tooling/version_guard.py 或 .github/workflows/ci.yml。",
                [f"撤回 {path} 中未经审批的受保护改动。",
                 "确需变更时向维护者申请仓外审批票据。仅本地调整策略时绑定当前 HEAD 和策略字节，"
                 "通过 NEXUS_VERSION_GUARD_APPROVAL 或 --approval 传入。CI 票据须绑定 base、head、target 和全部受保护路径。"])
    if code == "VERSION_DECLARATION_MISSING":
        return ("版本声明缺失或不可读。按对应文件的格式补齐最小合法声明。",
                "禁止移除策略锚点、使用占位版本或跳过声明检查。",
                [declaration_fix(policy, path, name, old, anchor)])
    if code == "VERSION_OWNER_UNKNOWN":
        return ("版本声明或插件身份的归属无法唯一识别。按路径对齐到唯一声明。",
                "禁止修改守卫掩盖归属冲突，或用新增同名声明覆盖旧声明。",
                [owner_fix(path, name, old, anchor)])
    return ("可信版本基线不可用。检查策略内容和 Git 基线参数后重试。",
            "禁止删除或覆写 tooling/version-policy.json，或改用未经确认的基线。",
            [f"检查 {path} 完整可读，修正 JSON 语法及重复键。可信基线中的策略有误时请维护者修复。",
             "确认 HEAD 可解析。CI 中核对 --base、--head 和提供的 --target 均为完整且可读取的提交 SHA，"
             "并检查这些提交中的策略文件。"])


def diagnostic(policy, code, path, *, name=None, old=None, new=None, anchor=None, policy_only=False):
    instruction, forbidden, alternatives = guidance(policy, code, path, name, old, anchor, policy_only)
    return dict(code=code, repository=policy["repository"], cycle=policy["cycle"], id=name or code.lower(),
                path=path, line=1, old=old, new=new, affected=[path],
                requiredAction="STOP_AND_ASK_USER", instruction=instruction, forbiddenBypass=forbidden,
                alternatives=alternatives, verifyCommand=VERIFY_COMMAND)


def unique_object(pairs):
    value = dict(pairs)
    if len(value) != len(pairs):
        raise ValueError("Duplicate JSON members")
    return value


def read_json(data):
    return json.loads(data, object_pairs_hook=unique_object)


def anchor_values(raw, anchor):
    if raw is None:
        return []
    if "json" in anchor:
        value = read_json(raw)
        for key in anchor["json"]:
            value = value[key]
        return [value]
    if "xml" in anchor:
        document = ElementTree.fromstring(raw)
        for element in document.iter():
            element.tag = element.tag.rsplit("}", 1)[-1]
        attribute = anchor.get("attribute")
        return [node.get(attribute) if attribute else (node.text or "").strip()
                for node in document.findall("./" + "/".join(anchor["xml"]))]
    source = raw.decode("utf-8")
    if "ini" in anchor:
        ini = configparser.ConfigParser(interpolation=None)
        section, key = anchor["ini"]
        start = re.search(r"^\[" + re.escape(section) + r"\]\s*$", source, re.M)
        if start is None:
            return []
        ini.read_string(re.split(r"\n(?=\[)", source[start.start():], maxsplit=1)[0])
        return [ini[section][key]]
    pattern = r"""^\s*(?:(?:public|private|internal|export)\s+)*const\s+(?:\w+\s+)?""" + re.escape(anchor["constant"])
    return [ast.literal_eval(value.removesuffix(" as const"))
            for raw in re.findall(pattern + r"\s*=\s*([^;\n]+)\s*[;\n]", source, re.M)
            if (value := raw.strip())]


def manifest_anchors(path, manifest):
    anchors = [dict(path=path, version=version, json=[key])
               for version, key in (("package", "packageVersion"), ("minHost", "minHostVersion"))]
    if "frontend" in manifest:
        anchors.append(dict(path=path, version="sdk", json=["frontend", "sdkVersion"]))
    return anchors


def discover_projects(policy, directory, files, anchors, errors):
    projects = sorted(path for path in files if re.fullmatch(r"[^/]+\.csproj", path))
    if len(projects) != 1:
        code = "VERSION_OWNER_UNKNOWN" if projects else "VERSION_DECLARATION_MISSING"
        errors.append(diagnostic(policy, code, directory, name="managed-entry-project", new=projects))
    workers = sorted(path for path in files if re.fullmatch(r"worker/[^/]+\.csproj", path))
    for project in projects + workers:
        path = directory + "/" + project
        anchors.append(dict(path=path, version="package", xml=["PropertyGroup", "Version"]))
        anchors.append(dict(path=path, version="sdk", xml=["ItemGroup", f"PackageReference[@Include='{SDK_REFERENCE}']"],
                            attribute="Version", template="[{version}]", optional=project in workers))


def discover_extensions(policy, paths, read, anchors, errors):
    shared = set(policy["extensionDiscovery"].get("sharedDirectories", []))
    directories = {}
    for path in paths:
        parts = path.split("/", 3)
        if len(parts) == 4 and parts[0] == "plugins" and parts[1] in EXTENSION_KINDS:
            directory = "/".join(parts[:3])
            directories.setdefault(directory, set()).add(parts[3])
    identities = {"extensionId": set(), "artifactName": set()}
    for directory, files in sorted(directories.items()):
        path = directory + "/extension.json"
        if "extension.json" not in files:
            if directory not in shared and any(file.endswith((".csproj", ".cs", ".ts", ".js", ".vue")) or
                                              file.startswith(("adapter/", "frontend/", "src/")) for file in files):
                errors.append(diagnostic(policy, "VERSION_DECLARATION_MISSING", path, name="extension-manifest"))
            continue
        try:
            manifest = read_json(read(path))
        except (ValueError, TypeError):
            manifest = None
        if not isinstance(manifest, dict):
            errors.append(diagnostic(policy, "VERSION_DECLARATION_MISSING", path, name="extension-manifest"))
            continue
        _, group, extension_id = directory.split("/")
        for name, expected in (("extensionId", extension_id), ("kind", EXTENSION_KINDS[group])):
            if manifest.get(name) != expected:
                errors.append(diagnostic(policy, "VERSION_OWNER_UNKNOWN", path, name=name, old=expected, new=manifest.get(name)))
        for name, seen in identities.items():
            value = manifest.get(name)
            if not isinstance(value, str) or not value or value.casefold() in seen:
                errors.append(diagnostic(policy, "VERSION_OWNER_UNKNOWN", path, name=name, new=value))
            else:
                seen.add(value.casefold())
        anchors.extend(manifest_anchors(path, manifest))
        if group == "managed":
            discover_projects(policy, directory, files, anchors, errors)


def check_view(policy, paths, read, *, retained=()):
    errors = []
    anchors = [*policy.get("anchors", []), *retained]
    if "extensionDiscovery" in policy:
        discover_extensions(policy, paths, read, anchors, errors)
    elif "extensionManifests" in policy:
        declared = set(policy["extensionManifests"])
        actual = {path for path in paths if EXTENSION.fullmatch(path)}
        for path in sorted(actual - declared):
            errors.append(diagnostic(policy, "VERSION_OWNER_UNKNOWN", path))
        for path in sorted(declared):
            raw = read(path)
            anchors.extend(manifest_anchors(path, read_json(raw) if raw else {}))
    for anchor in anchors:
        path, name = anchor["path"], anchor["version"]
        expected = policy["versions"][name]
        if "template" in anchor:
            expected = anchor["template"].replace("{version}", str(expected))
        try:
            values = anchor_values(read(path), anchor)
            if not values and anchor.get("optional"):
                continue
        except (ValueError, KeyError, TypeError, SyntaxError, ElementTree.ParseError, configparser.Error):
            values = []
        if len(values) != 1:
            code = "VERSION_OWNER_UNKNOWN" if values else "VERSION_DECLARATION_MISSING"
            errors.append(diagnostic(policy, code, path, name=name, old=expected, anchor=anchor))
        elif type(values[0]) is not type(expected) or values[0] != expected:
            errors.append(diagnostic(policy, "VERSION_CHANGE_REQUIRES_APPROVAL", path, name=name,
                                     old=expected, new=values[0], anchor=anchor))
    return errors


def protected_changes(before, after, paths):
    return {path: raw for path in paths if (raw := after.read(path)) != before.read(path)}


def read_approval(root, ticket):
    if ticket is None or Path(ticket).resolve().is_relative_to(root.resolve()):
        return {}
    return read_json(Path(ticket).read_bytes())


def approves_bytes(record, repository, base, changed):
    return (record.keys() == {"repository", "baseCommit", "files"} and record["repository"] == repository and
            record["baseCommit"] == base and
            record["files"] == {path: sha256(raw).hexdigest() for path, raw in changed.items()})



def approved(root, ticket, repository, base, head, target, changed, pr, bootstrap):
    record = read_approval(root, ticket)
    if record.get("repository") != repository:
        return False
    if record.keys() == {"repository", "baseCommit", "files"}:
        return (not bootstrap and all(raw is not None for raw in changed.values()) and
                approves_bytes(record, repository, base, changed) and
                all(changed[path] == raw for path, raw in pr.items()))
    return (record.get("base") == base and record.get("head") == head and record.get("target") == target
            and sorted(record.get("paths", [])) == sorted(changed) and record.get("bootstrap", False) is bootstrap
            and bool(record.get("approver", "").strip()) and bool(record.get("reason", "").strip()))


def commit(root, value):
    if not value or not re.fullmatch(r"(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})", value):
        raise ValueError("CI requires complete base, head and target commit IDs")
    return git(root, "rev-parse", "--verify", value + "^{commit}").decode().strip()


def inspect_ci(root, base, head, target, approval):
    base, head = commit(root, base), commit(root, head)
    ancestor = git(root, "merge-base", base, head).decode().strip()
    before, pr = GitView(root, base), GitView(root, head)
    if target is not None:
        target = commit(root, target)
        parents = git(root, "show", "-s", "--format=%P", target).decode().split()
        if (target == head and ancestor != base) or (target != head and parents != [base, head]):
            raise ValueError("CI target must match the ordered base and head")
    else:
        target = head if ancestor == base else git(root, "merge-tree", "--write-tree", base, head).decode().splitlines()[0]
    merged = GitView(root, target)
    paths = (POLICY, ENGINE, WORKFLOW)
    pr_changes = protected_changes(GitView(root, ancestor), pr, paths)
    changes = {**pr_changes, **protected_changes(before, merged, paths)}
    bootstrap = before.read(ENGINE) is None
    if bootstrap and (not merged.read(ENGINE) or any(merged.read(path) != pr.read(path) for path in (ENGINE, POLICY))):
        raise ValueError("CI bootstrap requires matching engine and policy")
    trusted = read_json((merged if bootstrap else before).read(POLICY))
    if (changes or bootstrap) and not approved(root, approval, trusted["repository"], base, head, target,
                                               changes, pr_changes, bootstrap):
        return [diagnostic(trusted, "VERSION_POLICY_CHANGED", path, old=base, new=target) for path in sorted(changes or {POLICY})]
    policy = read_json(merged.read(POLICY))
    if policy["repository"] != trusted["repository"]:
        raise ValueError("The version policy repository cannot change")
    errors = check_view(policy, merged.paths(), merged.read)
    if target != head:
        errors.extend(error for error in check_view(policy, pr.paths(), pr.read) if error not in errors)
    return errors


def inspect(root, *, mode="working-tree", base=None, head=None, target=None, approval=None, frozen=None, full=False):
    root = Path(root)
    identity = {"repository": root.name, "cycle": "0.18.0-unreleased"}
    try:
        if mode == "ci":
            return inspect_ci(root, base, head, target, approval)
        view = GitView(root, ":" if mode == "staged" else None)
        if frozen is not None:
            return check_view(read_json(view.read(POLICY)), set(frozen), view.read)
        prior = GitView(root, "HEAD")
        trusted = read_json(prior.read(POLICY))
        identity = {key: trusted[key] for key in identity}
        changes = protected_changes(prior, view, (POLICY, WORKFLOW))
        if changes:
            ticket = approval or os.environ.get("NEXUS_VERSION_GUARD_APPROVAL")
            if changes.keys() == {POLICY} and changes[POLICY] is not None and ticket:
                base = git(root, "rev-parse", "HEAD").decode().strip()
                candidate = read_json(changes[POLICY])
                if (candidate["repository"] == identity["repository"] and candidate["cycle"] == identity["cycle"] and
                        candidate["versions"] == trusted["versions"] and
                        approves_bytes(read_approval(root, ticket), identity["repository"], base, changes)):
                    paths = view.paths()
                    retained = [anchor for anchor in trusted.get("anchors", [])
                                if anchor["path"] in paths and anchor not in candidate.get("anchors", [])]
                    for path in set(trusted.get("extensionManifests", [])) & paths:
                        if path not in candidate.get("extensionManifests", []) and "extensionDiscovery" not in candidate:
                            retained.extend(manifest_anchors(path, read_json(view.read(path))))
                    return check_view(candidate, paths, view.read, retained=retained)
            return [diagnostic(identity, "VERSION_POLICY_CHANGED", path, new=mode, policy_only=changes.keys() == {POLICY})
                    for path in changes]
        return check_view(trusted, view.paths(), view.read)
    except (OSError, ValueError, KeyError, TypeError, AttributeError, SyntaxError) as error:
        return [diagnostic(identity, "VERSION_BASE_UNAVAILABLE", POLICY, new=str(error))]


def emit(errors, *, as_json=False):
    for item in errors:
        message = f"{item['code']} [{item['id']}] {item['old']!r} -> {item['new']!r}. {item['instruction']}"
        print(f"{item['path']}:{item['line']}: {message}", file=sys.stderr)
        print(f"  禁止绕过: {item['forbiddenBypass']}", file=sys.stderr)
        print("  替代方案:", file=sys.stderr)
        for number, alternative in enumerate(item["alternatives"], 1):
            print(f"    {number}. {alternative}", file=sys.stderr)
        print(f"  复验命令: {item['verifyCommand']}", file=sys.stderr)
        escaped = message.replace("%", "%25").replace("\r", "%0D").replace("\n", "%0A")
        path = (item["path"].replace("%", "%25").replace("\r", "%0D").replace("\n", "%0A")
                .replace(",", "%2C").replace(":", "%3A"))
        print(f"::error file={path},line={item['line']}::{escaped}", file=sys.stderr)
    print(json.dumps(errors, ensure_ascii=False) if as_json or errors else "version guard: PASS", flush=True)
    return int(bool(errors))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mode", choices=("working-tree", "staged", "ci"), default="working-tree")
    for name in ("base", "head", "target"):
        parser.add_argument("--" + name)
    parser.add_argument("--approval", type=Path)
    parser.add_argument("--root", type=Path, default=Path(__file__).resolve().parents[1])
    parser.add_argument("--json", action="store_true")
    args = parser.parse_args()
    if args.mode != "ci" and any((args.base, args.head, args.target)):
        parser.error("--base, --head and --target require --mode ci")
    return emit(inspect(args.root, mode=args.mode, base=args.base, head=args.head, target=args.target,
                        approval=args.approval), as_json=args.json)


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
    raise SystemExit(main())
