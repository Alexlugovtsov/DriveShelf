#!/usr/bin/env python3
"""Writes a demo catalog with made-up drives and folders, for screenshots and UI tests.

    python3 scripts/demo-catalog.py /tmp/demo.sqlite
    DRIVESHELF_CATALOG=/tmp/demo.sqlite open dist/DriveShelf.app   (or DriveShelf.exe on Windows)
"""
import random, sqlite3, sys, zlib
from datetime import datetime, timedelta, timezone

path = sys.argv[1]
db = sqlite3.connect(path)
db.executescript("""
drop table if exists project_items; drop table if exists projects;
create table if not exists drives(
  id text primary key, name text not null, serial text, model text, medium text default 'unknown',
  bus text, enclosure text, enclosure_name text, filesystem text,
  capacity integer default 0, free integer default 0, file_count integer default 0,
  grp text, color text, notes text,
  first_seen text, last_seen text, last_indexed text, health text default 'ok');
create table if not exists files(
  id integer primary key, drive_id text not null references drives(id) on delete cascade,
  path text not null, name text not null, ext text, kind text, size integer, modified text,
  hash text, scan integer default 0, unique(drive_id, path));
create index if not exists files_name on files(name collate nocase);
create index if not exists files_size_name on files(size, name);
create table if not exists projects(
  id integer primary key, name text not null, notes text, color text, created text,
  cost text, final_drive_id text, final_path text);
create table if not exists project_items(
  id integer primary key, project_id integer not null references projects(id) on delete cascade,
  drive_id text not null, path text not null, is_folder integer not null default 1, added text,
  backup_of integer references project_items(id) on delete set null,
  unique(project_id, drive_id, path));
delete from files; delete from drives;
""")
rnd = random.Random(7)
GB = 1 << 30
now = datetime(2026, 12, 1, tzinfo=timezone.utc)
iso = lambda d: d.strftime("%Y-%m-%dT%H:%M:%SZ")

projects = [("2024-07-12", "Lisbon"), ("2025-03-02", "Alps"), ("2025-05-18", "Wine"), ("2025-09-21", "Seaside"),
            ("2026-01-13", "Athens"), ("2026-02-22", "Snowboard"), ("2026-06-20", "Wedding"), ("2026-10-03", "Japan"),
            ("2026-10-04", "Japan"), ("2026-10-05", "JapanRAW")]

def shoot(day, name, n, seed):
    r = random.Random(seed)
    start = datetime.fromisoformat(day).replace(tzinfo=timezone.utc) + timedelta(hours=9)
    out = []
    for i in range(n):
        out.append((f"C{i + 1:04d}.MP4", "mp4", "video", r.randint(200, 900) * (1 << 20), start + timedelta(minutes=7 * i)))
        if i % 3 == 0:
            out.append((f"DSC{i + 1:05d}.ARW", "arw", "photo", r.randint(40, 60) * (1 << 20), start + timedelta(minutes=7 * i + 1)))
    return out

drives = {
    "ARCHIVE-A": ("Archive A", 4000 * GB, projects[:7], ""),
    "ARCHIVE-B": ("Archive B", 4000 * GB, projects[6:], ""),
    "BACKUP-01": ("Backup 01", 2000 * GB, projects[4:9], "_from-Archive-A/"),
    "SSD-01": ("SSD 01", 1000 * GB, projects[7:], ""),
}
for i, (did, (name, cap, projs, prefix)) in enumerate(drives.items()):
    files = []
    for k, (day, title) in enumerate(projs):
        folder = f"{prefix}{day}-{title}"
        n = 12 + zlib.crc32((day + title).encode()) % 17   # same folder = same files on every drive
        if did == "BACKUP-01" and title == "Athens":
            n -= 3   # an incomplete copy, shown as "differ"
        for fname, ext, kind, size, m in shoot(day, title, n, zlib.crc32((day + title).encode())):
            files.append((f"{folder}/{fname}", fname, ext, kind, size, iso(m)))
    if did == "ARCHIVE-A":
        files.append(("Music/Lisbon mix.wav", "Lisbon mix.wav", "wav", "audio", 80 << 20, iso(datetime(2023, 5, 1, tzinfo=timezone.utc))))
        files.append(("notes.txt", "notes.txt", "txt", "other", 2048, iso(now)))
    used = sum(f[4] for f in files)
    db.execute("insert into drives(id,name,medium,capacity,free,file_count,first_seen,last_seen,last_indexed) values(?,?,?,?,?,?,?,?,?)",
               (did, name, "hdd" if "ARCHIVE" in did else "ssd", cap, cap - used - 50 * GB, len(files),
                iso(now - timedelta(days=200)), iso(now - timedelta(days=i * 9)), iso(now - timedelta(days=i * 9))))
    db.executemany("insert into files(drive_id,path,name,ext,kind,size,modified) values(?,?,?,?,?,?,?)",
                   [(did, *f) for f in files])
# A project that spans drives: footage on two archives and a music file.
db.execute("insert into projects(id,name,notes,created,cost,final_drive_id,final_path) values(1,'Japan 2026','Edit for the channel, December',?,'2 400 €','SSD-01','Export/Japan 2026 final.mp4')", (iso(now),))
db.execute("insert into files(drive_id,path,name,ext,kind,size,modified) values('SSD-01','Export/Japan 2026 final.mp4','Japan 2026 final.mp4','mp4','video',?,?)", (6 << 30, iso(now)))
db.execute("insert into projects(id,name,created) values(2,'Wedding',?)", (iso(now),))
db.executemany("insert into project_items(id,project_id,drive_id,path,is_folder,added,backup_of) values(?,?,?,?,?,?,?)", [
    (1, 1, "ARCHIVE-B", "2026-10-03-Japan", 1, iso(now), None), (2, 1, "ARCHIVE-B", "2026-10-04-Japan", 1, iso(now), None),
    (3, 1, "SSD-01", "2026-10-05-JapanRAW", 1, iso(now), None), (4, 1, "ARCHIVE-A", "Music/Lisbon mix.wav", 0, iso(now), None),
    (5, 1, "ARCHIVE-A", "2026-12-Edit", 1, iso(now), None),
    (6, 1, "SSD-01", "2026-10-03-Japan", 1, iso(now), 1), (7, 1, "BACKUP-01", "_from-Archive-A/2026-10-03-Japan", 1, iso(now), 1),
    (8, 1, "ARCHIVE-B", "2026-10-05-JapanRAW", 1, iso(now), 3),   # RAW from SSD 01 backed up on Archive B
    (9, 2, "ARCHIVE-A", "2026-06-20-Wedding", 1, iso(now), None), (10, 2, "ARCHIVE-B", "2026-06-20-Wedding", 1, iso(now), 9)])
db.commit()
print(f"{path}: {len(drives)} drives, {db.execute('select count(*) from files').fetchone()[0]} files")
