import json
import unittest
import urllib.parse
import uuid
import test_host_boundary as host_boundary


class ControlRecordTests(unittest.TestCase):
    def setUp(self):
        self.host = host_boundary.HostBoundaryTests(methodName="runTest")
        self.host.setUp()

    def tearDown(self):
        self.host.tearDown()

    def test_reads_status(self):
        """actual status doctor and bounded empty history queries do not mint content or write runtime."""
        runtime = self.host.scope / "runtime"
        _, identity = self.host.start(runtime)
        address = identity["address"]
        baseline = self.record_state(runtime)
        for path, expected in (("/control/v1/status", "nexus.control.status"), ("/control/v1/doctor", "nexus.runtime.diagnostic")):
            status, body = self.host.request(address, path)
            self.assertEqual(200, status)
            data = json.loads(body)
            self.assertEqual(expected, data["format"])
            self.assertEqual(identity["instanceId"], data["instanceId"])
            for private in ("runtimeRoot", "databasePath", "subjectId", "resourceKey", "reasonCode", "secretId"):
                self.assertNotIn(private, data)
        run, attempt = str(uuid.uuid4()), str(uuid.uuid4())
        for path in ("/control/v1/records", "/control/v1/records/" + run + "/attempts"):
            status, body = self.host.request(address, path)
            self.assertEqual(200, status)
            self.assertEqual([], json.loads(body)["items"])
        queries = [
            dict(limit="201"), dict(limit="01"), dict(limit="0"), dict(unknown="1"),
            dict(endedFromInclusive="2026-10-22T00:00:00+08:00"),
            dict(endedFromInclusive="2026-10-22T00:00:00Z", endedUntilExclusive="2026-10-22T00:00:00Z"),
            dict(afterEndedAt="2026-10-22T00:00:00Z"),
            dict(lifecycle="running"), dict(lifecycle="unknown"), dict(lifecycle="Cancelled"),
        ]
        for query in queries:
            with self.subTest(query=query):
                status, _ = self.host.request(address, "/control/v1/records?" + urllib.parse.urlencode(query))
                self.assertEqual(400, status)
        status, body = self.host.request(address, "/control/v1/records?lifecycle=cancelled&business=succeeded")
        self.assertEqual(200, status)
        self.assertEqual([], json.loads(body)["items"])
        for utc in ("2026-10-22T00:00:00Z", "2026-10-22T00:00:00+00:00"):
            status, body = self.host.request(address, "/control/v1/records?" +
                                             urllib.parse.urlencode(dict(endedFromInclusive=utc)))
            self.assertEqual(200, status)
            self.assertEqual([], json.loads(body)["items"])
        for suffix in ("/logs", "/images", "/logs/main/main/description"):
            status, body = self.host.request(address, "/control/v1/records/" + run + "/attempts/" + attempt + suffix)
            self.assertEqual(409, status)
            self.assertEqual("resource_unavailable", json.loads(body)["code"])
        forged = dict(format="nexus.control.record-retirement", version=1, operationId=str(uuid.uuid4()),
                      afterSha256="", limit=1, contents=[dict(relativePath="outside/unknown", sha256="a" * 64)])
        status, _, _ = self.host.secret_request(address, "/control/v1/records/" + run + "/retire/images",
                                               json.dumps(forged).encode(), {"Content-Type": "application/json"})
        self.assertEqual(400, status)
        self.assertEqual(baseline, self.record_state(runtime))

    def record_state(self, runtime):
        return {path: value for path, value in self.host.durable_state(runtime).items()
                if not path.startswith("data/logs/host/")}


if __name__ == "__main__":
    unittest.main()
