#!/usr/bin/env python3
"""Builds the offline place list that Luma uses to name coordinates.

Source: https://download.geonames.org/export/dump/cities1000.zip (GeoNames, CC BY 4.0).
Usage:  python -I scripts/Build-Places.py cities1000.zip
"""
import gzip
import io
import os
import sys
import zipfile

# Parts of a city, and places that are gone, would hide the name people expect.
SKIP = {"PPLX", "PPLQ", "PPLH", "PPLW", "PPLCH"}
OUTPUT = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))),
                      "src", "Luma.Core", "Data", "places.tsv.gz")


def main(source):
    rows = []
    with zipfile.ZipFile(source) as archive, archive.open("cities1000.txt") as raw:
        for line in io.TextIOWrapper(raw, encoding="utf-8"):
            f = line.rstrip("\n").split("\t")
            name, plain, latitude, longitude = f[1], f[2], float(f[4]), float(f[5])
            code, country, population = f[7], f[8], int(f[14] or 0)
            if code in SKIP or not name:
                continue
            rows.append((-population, name, "" if plain == name else plain, country, latitude, longitude))
    rows.sort()
    text = "".join(f"{n}\t{p}\t{c}\t{lat:.4f}\t{lon:.4f}\t{-pop}\n" for pop, n, p, c, lat, lon in rows)
    with open(OUTPUT, "wb") as out, gzip.GzipFile(filename="", mode="wb", fileobj=out, mtime=0) as z:
        z.write(text.encode("utf-8"))
    print(f"{len(rows):,} places, {os.path.getsize(OUTPUT):,} bytes: {OUTPUT}")


if __name__ == "__main__":
    main(sys.argv[1])
