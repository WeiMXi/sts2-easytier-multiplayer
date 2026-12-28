"""Merge a SpireLink ModStorage data directory into a UTF-8 stream."""
import argparse
import gzip
from pathlib import Path
import re
import sys
import zlib


def read_pages(folder, slot):
    pages = {}
    for position in range(64):
        for suffix in (".txt.gz", ".txt"):
            path = folder / f"trace-{slot}-{position:02}{suffix}"
            if not path.is_file():
                continue
            try:
                opener = gzip.open if suffix.endswith(".gz") else open
                with opener(path, "rb") as stream:
                    raw = stream.read(256 * 1024 + 1)
                header, sep, body = raw.partition(b"\n")
                match = re.fullmatch(rb"trace\.v[34] generation=(\d{1,20}) page=(\d{1,20})", header.strip())
                if not sep or not match or len(raw) > 256 * 1024:
                    raise ValueError("bad header or oversized page")
                generation, page = map(int, match.groups())
                if page % 64 != position:
                    raise ValueError("unexpected page position")
                body.decode("utf-8")
                pages[generation, page] = body
            except (ValueError, OSError, EOFError, zlib.error) as error:
                print(f"Skipping {path.name}: {error}", file=sys.stderr)
    return pages


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("data", type=Path)
    parser.add_argument("--slot", type=int, choices=range(6))
    args = parser.parse_args()
    slot = args.slot
    if slot is None:
        try:
            slot = int((args.data / "trace-index.txt").read_text(encoding="utf-8-sig").strip())
            if slot not in range(6):
                raise ValueError
        except (OSError, ValueError):
            parser.error("missing or invalid trace-index.txt, specify --slot 0..5")
    pages = read_pages(args.data, slot)
    if not pages:
        parser.error("no readable pages in slot")
    generation, last = max(pages)
    first = max(0, last - 63)
    print(f"slot={slot} generation={generation} pages={first}..{last}", file=sys.stderr)
    for number in range(first, last + 1):
        body = pages.get((generation, number))
        if body is None:
            print(f"Missing page {number}", file=sys.stderr)
        else:
            sys.stdout.buffer.write(body)


if __name__ == "__main__":
    main()
