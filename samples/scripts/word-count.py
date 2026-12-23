# Example for samples/script.cs: counts the words in the Python files next to it and writes a report to /out.
import collections
import pathlib
import re

counts = collections.Counter()
for path in pathlib.Path("/script").glob("*.py"):
    counts.update(re.findall(r"[a-z_]+", path.read_text().lower()))

report = "\n".join(f"{n:4} {word}" for word, n in counts.most_common(10))
pathlib.Path("/out/word-count.txt").write_text(report + "\n")
print(report)
