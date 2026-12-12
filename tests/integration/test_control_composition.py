import contextlib
import http.client
import hashlib
from email.parser import BytesParser
from email.policy import default
import json
import os
import re
import socket
import time
import subprocess
import unittest
import urllib.error
import urllib.parse
import urllib.request
import uuid
import queue
import threading
import test_host_boundary as host_boundary
import test_control_automation as automation_control


class ControlCompositionTests(unittest.TestCase):
    def setUp(self):
        self.host = host_boundary.HostBoundaryTests(methodName="runTest")
        self.host.setUp()

    def tearDown(self):
        self.host.tearDown()

    def post(self, address, path, command):
        status, data, _ = self.host.secret_request(
            address, path, json.dumps(command).encode(), {"Content-Type": "application/json"})
        return status, json.loads(data) if data else None

    def get(self, address, path):
        status, raw = self.host.request(address, path)
        self.assertEqual(200, status, raw)
        return json.loads(raw)

    def test_shares_definitions(self):
        """actual template export import and cli unique name resolution share current definition owners."""
        runtime = self.host.scope / "runtime"
        _, started = self.host.start(runtime)
        address = started["address"]
        helper = automation_control.ControlAutomationTests(methodName="runTest")
        helper.host = self.host
        _, (_, script, _, _) = helper.seed(address)
        exported = self.get(address, "/control/v1/automation/export?revision=1&templateScriptId=" + script)
        self.assertEqual("scriptTemplate", exported["bundle"]["exportKind"])
        target_runtime = self.host.scope / "target"
        _, target = self.host.start(target_runtime)
        roots = [dict(id=item["id"], path=str(self.host.executable.parent)) for item in exported["bundle"]["roots"]]
        command = dict(format="nexus.control.automation-import", version=1, operationId=str(uuid.uuid4()),
                       expectedRevision=0, action="preview", previewDigest="0" * 64,
                       bundle=exported["bundle"], roots=roots, attachments=[])
        status, preview = self.post(target["address"], "/control/v1/automation/import/preview", command)
        self.assertEqual(200, status)
        self.assertTrue(preview["canApply"])
        apply = command | dict(action="apply", previewDigest=preview["previewDigest"])
        result_path = "/control/v1/automation/import/result/" + command["operationId"] + "?requestDigest="
        self.assertEqual(404, self.host.request(target["address"], result_path + preview["requestDigest"])[0])
        self.assertEqual(202, self.post(target["address"], "/control/v1/automation/import/apply", apply)[0])
        result = self.get(target["address"], result_path + preview["requestDigest"])
        self.assertEqual((command["operationId"], "published", 1, False),
                         (result["operationId"], result["state"], result["catalogRevision"], result["isNew"]))
        self.assertEqual(409, self.host.request(target["address"], result_path + "0" * 64)[0])
        saved = self.get(target["address"], "/control/v1/automation")
        self.assertEqual(1, len(saved["bundle"]["scripts"]))
        name = saved["bundle"]["scripts"][0]["name"]
        command_line = [str(self.host.executable), "control", "resolve", "--address", target["address"],
                        "--kind", "script", "--value", name]
        result = subprocess.run(command_line, stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=30,
                                creationflags=subprocess.CREATE_NO_WINDOW)
        self.assertEqual(0, result.returncode, result.stderr)
        envelope = json.loads(result.stdout)
        self.assertEqual(200, envelope["status"])
        self.assertEqual(saved["bundle"]["scripts"][0]["id"], envelope["body"]["id"])
        resolved = self.get(target["address"], "/control/v1/automation/resolve?kind=script&value=" + envelope["body"]["id"])
        self.assertEqual(envelope["body"], resolved)

    def test_exports_frozen_template_files(self):
        """One authorized response carries every byte of the selected template or fails as a whole."""
        _, started = self.host.start(self.host.scope / "source")
        helper = automation_control.ControlAutomationTests(methodName="runTest")
        helper.host = self.host
        _, (_, script, _, _) = helper.seed(started["address"])
        manifest = self.get(started["address"], "/control/v1/automation/export?revision=1&templateScriptId=" + script)["bundle"]
        for count in (0, 1, 8):
            with self.subTest(count=count):
                _, target = self.host.start(self.host.scope / ("target-" + str(count)))
                address = target["address"]
                files, attachments, contents = [], [], {}
                for i in range(count):
                    name = f"asset-{i}.bin"
                    data = bytes([0, 255, i, 10, 13]) * 43
                    file = self.host.scope / name
                    file.write_bytes(data)
                    identity = str(uuid.uuid4())
                    contents["attachments/" + name] = data
                    attachments.append(dict(id=identity, path="attachments/" + name, sizeBytes=len(data),
                                            sha256=hashlib.sha256(data).hexdigest()))
                    files.append(dict(id=identity, path=str(file)))
                body = dict(format="nexus.control.automation-import", version=1, action="preview",
                            operationId=str(uuid.uuid4()), expectedRevision=0, previewDigest="0" * 64,
                            bundle=manifest | dict(attachments=attachments), attachments=files,
                            roots=[dict(id=r["id"], path=str(self.host.executable.parent)) for r in manifest["roots"]])
                status, preview = self.post(address, "/control/v1/automation/import/preview", body)
                self.assertEqual((200, True), (status, preview.get("canApply")), preview)
                status, receipt = self.post(address, "/control/v1/automation/import/apply",
                                            body | dict(action="apply", previewDigest=preview["previewDigest"]))
                self.assertEqual(202, status, receipt)
                observed = self.get(address, "/control/v1/automation/import/result/" + body["operationId"] +
                                    "?requestDigest=" + preview["requestDigest"])
                self.assertEqual(("published", 1, receipt["journalId"]),
                                 (observed["state"], observed["catalogRevision"], observed["journalId"]))
                self.assertFalse(observed["isNew"])
                catalog = self.get(address, "/control/v1/automation")
                selected = catalog["bundle"]["scripts"][0]["id"]
                route = "/control/v1/automation/export/files?templateScriptId=" + selected + "&revision="
                self.assertEqual(409, self.host.request(address, route + "0")[0])
                with urllib.request.urlopen(address + route + str(catalog["catalogRevision"]), timeout=15) as response:
                    prefix = ("Content-Type: " + response.headers["Content-Type"] + "\r\n\r\n").encode("ascii")
                    multipart = BytesParser(policy=default).parsebytes(prefix + response.read())
                parts = {part.get_param("name", header="content-disposition"): part.get_payload(decode=True)
                         for part in multipart.iter_parts()}
                self.assertEqual(count + 2, len(parts))
                self.assertEqual(b"1", parts["complete"])
                bundle = json.loads(parts["bundle"])
                self.assertEqual(selected, bundle["scripts"][0]["id"])
                self.assertEqual(contents, {a["path"]: parts[a["id"]] for a in bundle["attachments"]})

    def start_waiting_queue(self, completion_action):
        runtime = self.host.scope / "runtime"
        _, started = self.host.start(runtime)
        address = started["address"]
        helper = automation_control.ControlAutomationTests(methodName="runTest")
        helper.host = self.host
        _, (root_id, script_id, _, binding) = helper.seed(address)
        executable = __import__("pathlib").Path(os.environ["NEXUS_PROCESS_FIXTURE_EXE"])
        original = self.get(address, "/control/v1/automation")
        script = next(item for item in original["bundle"]["scripts"] if item["id"] == script_id)
        marker = self.host.scope / "running-editor-free-worker"
        script = script | dict(executable=dict(rootId=root_id, relative=executable.name),
                               arguments=["process-output", "wait", str(marker)],
                               limits=dict(maximumAttempts=1, stallTimeoutSeconds=120, totalTimeoutSeconds=120),
                               judgement=dict(language="keywords", successKeywords=["never-complete"], failureKeywords=[]))
        queue_id = str(uuid.uuid4())
        change = helper.change(1,
            roots=[dict(id=root_id, expectedRevision=1, name="actual-owned-worker", kind="external", path=str(executable.parent))],
            scripts=[dict(expectedRevision=1, value=script)],
            queues=[dict(expectedRevision=0, value=dict(id=queue_id, name="local-completion-origin", scriptIds=[script["id"]], order=0,
                                                       completionAction=completion_action, notifyEnabled=False, notificationTaskIds=[]))])
        self.assertEqual(200, self.post(address, "/control/v1/automation/change", change)[0])
        settings = self.get(address, "/control/v1/settings/service")
        selection = dict(format="nexus.control.execution-selection", version=1, target=dict(kind="queue", queueId=queue_id),
                         expectedCatalogRevision=2, expectedSettingsRevision=settings["revision"])
        operation = str(uuid.uuid4())
        status, accepted = self.post(address, "/control/v1/execution/start/" + operation, selection)
        self.assertEqual(202, status)
        ready = self.host.native_path(marker.with_name(marker.name + ".output-ready"))
        deadline = time.monotonic() + 45
        while not ready.exists():
            self.assertLess(time.monotonic(), deadline)
            time.sleep(0.02)
        return address, operation, accepted, selection, deadline

    def cancel_waiting_queue(self, address, operation, accepted):
        cancel_id = str(uuid.uuid4())
        cancellation = dict(format="nexus.control.execution-cancellation", version=1,
                            runId=accepted["runId"], attemptId=accepted["attemptId"])
        status, cancelled = self.post(address, "/control/v1/execution/" + operation + "/cancel/" + cancel_id, cancellation)
        self.assertEqual(202, status)
        self.assertEqual("dispatch-closed", cancelled["acknowledgement"])

    def open_control_stream(self, address, path, stack):
        try:
            response = urllib.request.urlopen(address + path, timeout=10)
        except urllib.error.HTTPError as error:
            with error:
                self.assertEqual(503, error.code, path)
                self.assertEqual("control_busy", json.load(error)["code"])
                return None
        self.assertEqual("text/event-stream", response.headers.get_content_type())
        return stack.enter_context(response)

    def control_stream_paths(self, address, accepted):
        snap = self.get(address, "/control/v1/events/snapshot")
        active = self.get(address, "/control/v1/execution/active")["items"]
        current = next(row for row in active if row["runId"] == accepted["runId"])
        step = urllib.parse.quote(current["steps"][0]["stepId"], safe="")
        event = f'/control/v1/events?streamId={snap["streamId"]}&afterSequence={snap["sequence"]}'
        log = f'/control/v1/execution/runs/{accepted["runId"]}/attempts/{accepted["attemptId"]}/logs/{step}/main/events'
        return event, log

    def test_dashboard_size_preferences(self):
        _, started = self.host.start(self.host.scope / "runtime")
        address = started["address"]
        path = "/control/v1/settings/interface"
        before = self.get(address, path)
        values = {key: value for key, value in before["values"].items() if value is not None}
        values["dashboardSizes"] = {"game-activities": "extra", "quick-memo": "medium"}
        values["theme"] = "light" if values["theme"] == "dark" else "dark"
        status, saved = self.post(address, path + "/change", dict(format="nexus.control.interface-change", version=1,
            operationId=str(uuid.uuid4()), expectedRevision=before["revision"], values=values))
        self.assertEqual(200, status, saved)
        self.assertEqual(before["revision"] + 1, saved["revision"])
        self.assertEqual(values["dashboardSizes"], saved["values"]["dashboardSizes"])
        self.assertEqual(saved, self.get(address, path))
        values["dashboardSizes"]["quick-memo"] = "unbounded"
        status, _ = self.post(address, path + "/change", dict(format="nexus.control.interface-change", version=1,
            operationId=str(uuid.uuid4()), expectedRevision=saved["revision"], values=values))
        self.assertEqual(400, status)
        self.assertEqual(saved, self.get(address, path))


if __name__ == "__main__":
    unittest.main()
