"""Compare live fixture data while the idle scheduler has no work."""
import contextlib
import hashlib
import json
import sqlite3

def database_snapshot(runtime):
    with contextlib.closing(sqlite3.connect((runtime / "state/nexus.db").as_uri() + "?mode=ro", uri=True)) as database:
        database.execute("BEGIN")
        identity = json.loads((runtime / "instance.json").read_bytes())["instanceId"]
        if database.execute("SELECT instance_id FROM state_identity WHERE singleton=1;").fetchall() != [(identity,)]:
            raise ValueError("live_fixture_schema_unknown")
        if any(json.loads((runtime / "data/config" / f"{kind}.json").read_bytes()) for kind in ("queues", "schedules")):
            raise ValueError("live_fixture_requires_no_scheduled_work")
        definitions = database.execute("SELECT type,name,tbl_name,sql FROM sqlite_schema ORDER BY type,name;").fetchall()
        contents = {}
        for _, table, _, _ in (entry for entry in definitions if entry[0] == "table"):
            rows = database.execute('SELECT * FROM "' + table.replace('"', '""') + '" LIMIT 4097;').fetchall()
            if len(rows) > 4096:
                raise ValueError("fixture_snapshot_row_limit")
            encoded = [json.dumps(row, ensure_ascii=False, default=lambda value: {"blobHex": value.hex()}) for row in rows]
            contents[table] = sorted(encoded)
        encoded = json.dumps({"schema": definitions, "tables": contents}, ensure_ascii=False, sort_keys=True).encode()
        return hashlib.sha256(encoded).hexdigest()
