"""Adds about 300,000 catalog entries over 28 years to a smoke-test catalog. No media files are created."""
import datetime
import random
import sqlite3
import sys

random.seed(5)
db = sqlite3.connect(sys.argv[1] + "/catalog.db")
db.execute("INSERT INTO sources VALUES('volume:gone','E:\\Photos','2026-01-01T00:00:00Z')")
base = datetime.datetime(1, 1, 1)
sizes = [(4000, 3000), (3000, 4000), (4000, 2250), (2250, 4000), (3000, 2000), (3000, 3000)]
months = [(y, m) for y in range(1999, 2027) for m in range(1, 13) if (y, m) < (2026, 12)]
weights = [random.lognormvariate(6, 1.3) for _ in months]
total = sum(weights)
media, metadata = [], []
for (year, month), weight in zip(months, weights):
    # One very large month and one tiny month, as in real libraries.
    count = {(2016, 8): 39926, (2011, 3): 2}.get((year, month), int(weight / total * 260000) + 1)
    for i in range(count):
        taken = datetime.datetime(year, month, random.randint(1, 28), random.randint(7, 16), random.randint(0, 59), random.randint(0, 59))
        ticks = int((taken - base).total_seconds()) * 10**7
        key = ("volume:gone", f"{year}\\{month:02}\\IMG_{year}{month:02}_{i:05}.jpg", 2000000 + i, ticks)
        media.append((*key, "photo"))
        metadata.append((*key, ticks, "EXIF", *random.choice(sizes)))
db.executemany("INSERT INTO media VALUES(?,?,?,?,?)", media)
db.executemany(
    "INSERT INTO metadata(source_id,relative_path,length,modified_ticks,taken_ticks,date_origin,width,height,duration,orientation)"
    " VALUES(?,?,?,?,?,?,?,?,0,1)", metadata)
db.commit()
db.execute("PRAGMA wal_checkpoint(TRUNCATE)")
db.close()
print(len(media))
