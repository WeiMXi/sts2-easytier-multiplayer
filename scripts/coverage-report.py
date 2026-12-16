"""Summarize executable mod lines linked into the portable tests, once per source line."""
import os
from pathlib import Path
import sys
import xml.etree.ElementTree as ET

source = Path("sts2-lan-connect/Scripts").resolve()
hits = {}
for cls in ET.parse(sys.argv[1]).iter("class"):
    path = Path(cls.attrib["filename"]).resolve()
    if not path.is_relative_to(source) or not path.is_file():
        continue
    for line in cls.findall("./lines/line"):
        key = (path, int(line.attrib["number"]))
        hits[key] = hits.get(key, False) or int(line.attrib["hits"]) > 0
files = len({path for path, _ in hits})
if not hits:
    sys.exit("Missing portable mod coverage data")
covered = sum(hits.values())
percent = 100 * covered / len(hits)
summary = (f"### Portable mod line coverage — {percent:.2f}%\n\n"
           f"{covered:,} / {len(hits):,} executable lines across {files} mod files. "
           "Only source linked into portable tests is counted. Game-only code and test fixtures are excluded.\n")
print(summary)
if os.getenv("GITHUB_STEP_SUMMARY"):
    with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as output:
        output.write(summary)
if files < 40 or len(hits) < 3500 or percent < 50:
    sys.exit("Expected at least 50% line coverage across 40 files and 3,500 portable lines")
