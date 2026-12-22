"""Build a new plugin database from legacy scan files and a read-only Jellyfin catalog."""
import argparse
import json
import re
import sqlite3
import uuid
from contextlib import closing
from datetime import datetime, timezone
from pathlib import Path, PurePosixPath


SCHEMA = """
PRAGMA foreign_keys=ON;
PRAGMA user_version=1;
CREATE TABLE recordings(
  item_id TEXT PRIMARY KEY,
  path TEXT NOT NULL UNIQUE,
  size INTEGER NOT NULL CHECK(size >= 0),
  recorded_at TEXT,
  date_source TEXT NOT NULL
);
CREATE INDEX by_recording_date ON recordings(recorded_at DESC);
CREATE TABLE scans(
  item_id TEXT NOT NULL REFERENCES recordings ON DELETE CASCADE,
  kind TEXT NOT NULL CHECK(kind IN ('decode','transport')),
  metrics TEXT NOT NULL CHECK(json_valid(metrics)),
  PRIMARY KEY(item_id, kind)
);
CREATE TABLE damage(
  item_id TEXT NOT NULL REFERENCES recordings ON DELETE CASCADE,
  second INTEGER NOT NULL,
  blocks INTEGER NOT NULL,
  video INTEGER NOT NULL,
  audio INTEGER NOT NULL,
  warnings INTEGER NOT NULL,
  PRIMARY KEY(item_id, second)
);
"""


def utc(value):
    if not value:
        return None
    # Jellyfin timestamps have seven fractional digits; reports use seconds.
    dt = datetime.fromisoformat(re.sub(r"\.\d+", "", value).replace("Z", "+00:00"))
    if not dt.tzinfo:
        dt = dt.replace(tzinfo=timezone.utc)
    return dt.astimezone(timezone.utc).isoformat(timespec="seconds")


def build(output, rows):
    # Publish only after a successful transaction and integrity check.
    tmp = output.with_name(output.name + ".new")
    tmp.touch(mode=0o600, exist_ok=False)
    try:
        with closing(sqlite3.connect(tmp)) as db, db:
            db.executescript(SCHEMA)
            for item, path, size, recorded, source, scans in rows:
                db.execute("INSERT INTO recordings VALUES(?,?,?,?,?)",
                           (item, path, size, recorded, source))
                for kind, row in scans.items():
                    metrics = {k: v for k, v in row.items() if k not in
                               ("path", "size", "bytes", "damage_map")}
                    db.execute("INSERT INTO scans VALUES(?,?,?)", (item, kind, json.dumps(metrics)))
                    if kind == "decode":
                        for event in row.get("damage_map", []):
                            second, blocks, video, audio, *warnings = event
                            db.execute("INSERT INTO damage VALUES(?,?,?,?,?,?)",
                                       (item, second, blocks, video, audio, warnings[0] if warnings else 0))
            if db.execute("PRAGMA integrity_check").fetchone() != ("ok",):
                raise RuntimeError("Integrity check failed")
        # Hard link rather than replace: never overwrite an existing live database.
        output.hardlink_to(tmp)
    finally:
        tmp.unlink(missing_ok=True)


def collect(data, archive, old_root, host_root, library_root, deleted, server_data_root=None):
    # ApplicationHost.ReverseVirtualPath uses this prefix inside the server's
    # DataPath. The host's --data mount need not have the same absolute name.
    items = {}
    with closing(sqlite3.connect((data / "jellyfin.db").resolve().as_uri() + "?mode=ro", uri=True)) as db:
        for item, path, created in db.execute("SELECT Id, Path, DateCreated FROM BaseItems WHERE Path LIKE '%.ts'"):
            if server_data_root and path.startswith('%AppDataPath%/'):
                path = str(server_data_root / path.removeprefix('%AppDataPath%/'))
            # A catalog refresh may temporarily leave multiple IDs at one path.
            items[path] = None if path in items else (uuid.UUID(item).hex, created)
    timer_file = data / "livetv/timers.json"
    timers = json.loads(timer_file.read_text()) if timer_file.exists() else []
    starts = {t["RecordingPath"]: t["StartDate"] for t in timers
              if t.get("RecordingPath") and t.get("StartDate") and t.get("Status") == "Completed"}
    grouped = {}
    for name, kind, key in [("dvr_results.jsonl", "decode", "size"), ("dvr_raw.jsonl", "transport", "bytes")]:
        file = archive / name
        if not file.exists():
            continue
        with file.open(encoding="utf-8") as lines:
            for line in lines:
                if not line.strip():
                    continue
                row = json.loads(line)
                grouped.setdefault((row["path"], row[key]), {})[kind] = row
    rows = []
    counts = dict(deleted=0, unrelated=0, unmatched=0, timers=0, estimated=0)
    for (original, size), scans in grouped.items():
        if (original, size) in deleted:
            counts["deleted"] += 1
            continue
        if original.lower().endswith(".d.ts"):
            counts["unrelated"] += 1
            continue
        relative = PurePosixPath(original).relative_to(old_root)
        if ".." in relative.parts:
            raise ValueError("Invalid relative path")
        path = str(library_root / relative)
        file = host_root / relative
        if not items.get(path) or not file.is_file() or file.stat().st_size != size:
            counts["unmatched"] += 1
            continue
        item, created = items[path]
        start = starts.get(path) or starts.get(original)
        counts["timers" if start else "estimated"] += 1
        rows.append((item, path, size, utc(start or created), "timer" if start else "created", scans))
    print("Matched:", len(rows), "packet reports:", sum("transport" in r[-1] for r in rows), counts)
    if not rows or counts["unmatched"]:
        raise ValueError("Unmatched items or unavailable media. Check mounts, deletion log and path mapping.")
    return rows


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--data", type=Path, required=True, help="Jellyfin data directory containing jellyfin.db")
    parser.add_argument("--server-data-root", type=PurePosixPath, help="Same directory inside Jellyfin, e.g. /config/data")
    parser.add_argument("--archive", type=Path, required=True)
    parser.add_argument("--scan-root", type=PurePosixPath, required=True)
    parser.add_argument("--media-root", type=Path, required=True)
    parser.add_argument("--library-root", type=PurePosixPath, required=True)
    parser.add_argument("--deletion-log", type=Path)
    parser.add_argument("--output", type=Path, help="New database path; omit for dry run")
    args = parser.parse_args()
    deleted = set()
    if args.deletion_log:
        deleted = {(r["path"], r["size"]) for r in json.loads(args.deletion_log.read_text())["deleted"]}
    rows = collect(args.data, args.archive, args.scan_root, args.media_root, args.library_root, deleted, args.server_data_root)
    if args.output:
        build(args.output, rows)
