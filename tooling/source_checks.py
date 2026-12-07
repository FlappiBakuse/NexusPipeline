"""Check file boundaries and text hygiene without claiming product behavior."""
import json

from source_lint import check_text, source_names
from contract_codegen import expected_outputs
from version_guard import emit as emit_versions, inspect as inspect_versions


def check_source(root, records=None):
    frozen = None if records is None else [record["path"] for record in records]
    if emit_versions(inspect_versions(root, frozen=frozen)):
        return 1
    registry = json.loads((root / "tooling/generated_sources.json").read_text(encoding="utf-8"))
    generated = expected_outputs(root, shapes_only=False)
    for entry in registry["files"]:
        if entry["path"] == "apps/desktop/browser-login-limits.generated.cjs" and \
                entry["generator"] == "tooling/browser_login_contract.py" and \
                entry["verifyCommand"] == ["python", "-B", "tooling/browser_login_contract.py", "--check"]:
            from browser_login_contract import generate
            if (root / entry["path"]).read_bytes() != generate(root):
                raise ValueError("Desktop login limits differ from the Core owner")
            continue
        if entry["path"] == "apps/web/package-lock.json" and entry["generator"] == "npm" and entry["verifyCommand"] == ["python", "-B", "tooling/web_build.py", "--check-lock"]:
            from web_build import verify_lock
            verify_lock(root)
            continue
        if entry["generator"] != "tooling/contract_codegen.py" or entry["verifyCommand"] != ["python", "-B", "tooling/contract_codegen.py", "--check"]:
            raise ValueError("Unrecognized generated source verifier")
        relative = entry["path"]
        if relative not in generated or (root / relative).read_bytes() != generated[relative].encode("utf-8"):
            raise ValueError("Generated source does not match its authoritative generator")
    return check_text(root, source_names(root) if frozen is None else frozen)
