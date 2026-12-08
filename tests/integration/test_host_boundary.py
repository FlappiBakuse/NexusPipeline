import hashlib
import json
import os
from pathlib import Path
import queue
import subprocess
import tempfile
import threading
import unittest
import urllib.error
import urllib.request
import uuid
from host_boundary_state import database_snapshot


class HostBoundaryTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(os.environ["NEXUS_TEST_ROOT"]).resolve(strict=True)
        self.scope = Path(tempfile.mkdtemp(prefix="host-boundary-", dir=self.root)).resolve()
        self.executable = Path(os.environ["NEXUS_TEST_HOST_EXE"]).resolve(strict=True)
        self.binary_hash = hashlib.sha256(self.executable.read_bytes()).hexdigest()
        self.processes = []
        self.ready_processes = []

    def tearDown(self):
        for process in reversed(self.processes):
            if process.poll() is None:
                process.terminate()
                process.wait(timeout=15)
            if process.stdout:
                process.stdout.close()
            if process.stderr:
                process.stderr.close()
        self.assertEqual(self.binary_hash, hashlib.sha256(self.executable.read_bytes()).hexdigest())

    def spawn(self, runtime):
        process = subprocess.Popen(
            [str(self.executable), "serve", "--runtime-root", str(runtime), "--port", "0"],
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, encoding="utf-8",
            creationflags=subprocess.CREATE_NO_WINDOW,
        )
        self.processes.append(process)
        return process

    def start(self, runtime):
        process = self.spawn(runtime)
        output = queue.Queue()
        threading.Thread(target=lambda: output.put(process.stdout.readline()), daemon=True).start()
        line = output.get(timeout=30)
        self.assertTrue(line, "Host exited before reporting readiness")
        identity = json.loads(line)
        self.assertEqual(process.pid, identity["processId"])
        self.assertEqual("host.ready", identity["kind"])
        self.ready_processes.append((runtime.resolve(), process))
        return process, identity

    @staticmethod
    def native_path(path):
        resolved = path.resolve()
        owner = Path(os.environ["NEXUS_TEST_ROOT"]).resolve(strict=True)
        if owner not in resolved.parents:
            raise ValueError("Fixture path is outside the owned test root")
        return Path("\\\\?\\" + str(resolved))

    def files(self, root):
        result = {}
        active = any(path == root.resolve() and process.poll() is None for path, process in self.ready_processes)
        if active:
            result["state/nexus.db"] = {"committedDataSha256": database_snapshot(root)}
        native = self.native_path(root)
        for path in native.rglob("*"):
            if not path.is_file():
                continue
            relative = path.relative_to(native).as_posix()
            if active and relative in {"state/nexus.db", "state/nexus.db-wal", "state/nexus.db-shm"}:
                continue
            if path.name == "instance.lock":
                stat = path.stat()
                result[relative] = {"sizeBytes": stat.st_size, "fileId": stat.st_ino}
            else:
                result[relative] = hashlib.sha256(path.read_bytes()).hexdigest()
        return result

    @staticmethod
    def request(address, path, origin=None, method="GET", headers=None):
        headers = dict(headers or {})
        if origin:
            headers["Origin"] = origin
        request = urllib.request.Request(address + path, headers=headers, method=method)
        try:
            with urllib.request.urlopen(request, timeout=10) as response:
                return response.status, response.read()
        except urllib.error.HTTPError as error:
            with error:
                return error.code, error.read()

    def test_rejects_origin(self):
        """untrusted origin and unsupported write do not modify the instance."""
        runtime = self.scope / "runtime"
        _, identity = self.start(runtime)
        before = self.files(runtime)
        self.assertEqual(403, self.request(identity["address"], "/control/v1/capabilities", "https://example.invalid")[0])
        self.assertEqual(405, self.request(identity["address"], "/control/v1/capabilities", method="POST")[0])
        self.assertEqual(200, self.request(identity["address"], "/control/v1/capabilities", identity["address"])[0])
        self.assertEqual(before, self.files(runtime))

    def test_leases_instance(self):
        """instance lease blocks a second host and identity survives restart."""
        runtime = self.scope / "runtime"
        first, identity = self.start(runtime)
        before = self.files(runtime)
        second = self.spawn(runtime)
        second.communicate(timeout=30)
        self.assertEqual(1, second.returncode)
        self.assertEqual(before, self.files(runtime))
        first.terminate()
        first.wait(timeout=15)
        _, restarted = self.start(runtime)
        self.assertEqual(identity["instanceId"], restarted["instanceId"])

    @staticmethod
    def secret_request(address, route, body=None, headers=None, method="POST"):
        request = urllib.request.Request(address + route, data=body, headers=headers or {}, method=method)
        try:
            response = urllib.request.urlopen(request, timeout=15)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            return response.status, response.read(), dict(response.headers)

    @staticmethod
    def mutation(operation=None, revision=0, disposition="set"):
        return {"Nexus-Operation-Id": operation or str(uuid.uuid4()), "Nexus-Expected-Revision": str(revision),
                "Nexus-Secret-Disposition": disposition, "Content-Type": "text/plain; charset=utf-8"}

    @staticmethod
    def secret_route():
        return "/control/v1/secrets/fixture-extension/" + str(uuid.uuid4()) + "/password"

    def assert_secret_absent(self, runtime, material):
        """assert no secret material."""
        native = self.native_path(runtime)
        for path in native.rglob("*"):
            if path.is_file():
                data = path.read_bytes()
                for encoding in ("utf-8", "utf-16-le"):
                    self.assertNotIn(material.encode(encoding), data, str(path.relative_to(native)))

    def durable_state(self, runtime):
        return self.files(runtime)


if __name__ == "__main__":
    unittest.main()
