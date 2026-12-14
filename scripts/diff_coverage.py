#!/usr/bin/env python3
"""Check the line and branch coverage of the lines a change adds or modifies.

The script reads Cobertura reports and the diff between a base revision and HEAD. It counts only the changed lines that
a report lists as coverable, so comments, tests and files outside the measured assemblies do not count. It fails when
the covered share of those lines or of their branches is below the given minimum.
"""

import argparse
import re
import subprocess
import sys
import xml.etree.ElementTree as ElementTree
from dataclasses import dataclass, field
from pathlib import Path

HUNK_HEADER = re.compile(r"^@@ -\d+(?:,\d+)? \+(?P<start>\d+)(?:,(?P<count>\d+))? @@")
CONDITION_COVERAGE = re.compile(r"\((?P<covered>\d+)/(?P<total>\d+)\)")


@dataclass
class LineCoverage:
    hits: int = 0
    covered_branches: int = 0
    total_branches: int = 0

    def merge(self, other: "LineCoverage") -> None:
        # A line can belong to several classes of a report, for example a lambda and its enclosing method.
        self.hits = max(self.hits, other.hits)
        self.covered_branches = max(self.covered_branches, other.covered_branches)
        self.total_branches = max(self.total_branches, other.total_branches)


@dataclass
class Result:
    covered_lines: int = 0
    total_lines: int = 0
    covered_branches: int = 0
    total_branches: int = 0
    uncovered: dict[str, list[int]] = field(default_factory=dict)


def unquote_path(path: str) -> str:
    """Return a path of a diff header without the quotes and escapes git writes around unusual characters."""
    if not (len(path) >= 2 and path.startswith('"') and path.endswith('"')):
        return path
    escapes = {"a": 7, "b": 8, "t": 9, "n": 10, "v": 11, "f": 12, "r": 13, '"': 34, "\\": 92}
    raw = bytearray()
    text = path[1:-1]
    index = 0
    while index < len(text):
        character = text[index]
        if character == "\\" and index + 1 < len(text):
            following = text[index + 1]
            if following in "01234567":
                raw.append(int(text[index + 1:index + 4], 8))
                index += 4
                continue
            raw.append(escapes.get(following, ord(following)))
            index += 2
            continue
        raw.extend(character.encode("utf-8"))
        index += 1
    return raw.decode("utf-8", errors="replace")


def changed_lines(diff_text: str) -> dict[str, set[int]]:
    """Return the added or modified line numbers of each file in a unified diff with zero context lines.

    A file header is read only between a `diff --git` line and the first hunk of that file. Inside a hunk, an added
    line whose content starts with `++ ` reads as `+++ ` and would otherwise end the file.
    """
    changes: dict[str, set[int]] = {}
    current: str | None = None
    in_header = False
    for line in diff_text.splitlines():
        if line.startswith("diff --git "):
            in_header = True
            current = None
            continue
        if in_header and line.startswith("+++ "):
            target = unquote_path(line[4:].strip())
            current = target[2:] if target.startswith("b/") else None
            continue
        header = HUNK_HEADER.match(line)
        if header:
            in_header = False
            if current is not None:
                start = int(header.group("start"))
                count = int(header.group("count") or "1")
                changes.setdefault(current, set()).update(range(start, start + count))
    return changes


def resolve_report_path(filename: str, sources: list[str], repo_root: Path) -> str | None:
    """Map a Cobertura file name to a path relative to the repository root, or None when it lies outside it."""
    # A relative source of the report is read against the repository root, so the result does not depend on the
    # directory the script runs in. An absolute source stays as it is.
    candidates = [Path(filename)] if Path(filename).is_absolute() else [repo_root / source / filename for source in sources]
    candidates.append(repo_root / filename)
    for candidate in candidates:
        resolved = candidate.resolve()
        if resolved.is_file() and resolved.is_relative_to(repo_root):
            return resolved.relative_to(repo_root).as_posix()
    return None


def read_report(report: Path, repo_root: Path) -> dict[str, dict[int, LineCoverage]]:
    """Return the coverage of each coverable line of a Cobertura report, keyed by repository-relative path."""
    root = ElementTree.parse(report).getroot()
    sources = [source.text.strip() for source in root.iter("source") if source.text]
    coverage: dict[str, dict[int, LineCoverage]] = {}
    for class_element in root.iter("class"):
        path = resolve_report_path(class_element.get("filename", ""), sources, repo_root)
        if path is None:
            continue
        lines = coverage.setdefault(path, {})
        for line_element in class_element.iter("line"):
            number = int(line_element.get("number", "0"))
            line = LineCoverage(hits=int(line_element.get("hits", "0")))
            branch = CONDITION_COVERAGE.search(line_element.get("condition-coverage", ""))
            if line_element.get("branch", "").lower() == "true" and branch:
                line.covered_branches = int(branch.group("covered"))
                line.total_branches = int(branch.group("total"))
            lines.setdefault(number, LineCoverage()).merge(line)
    return coverage


def measure(changes: dict[str, set[int]], coverage: dict[str, dict[int, LineCoverage]]) -> Result:
    result = Result()
    for path in sorted(changes.keys() & coverage.keys()):
        for number in sorted(changes[path] & coverage[path].keys()):
            line = coverage[path][number]
            result.total_lines += 1
            result.covered_branches += line.covered_branches
            result.total_branches += line.total_branches
            if line.hits > 0:
                result.covered_lines += 1
            else:
                result.uncovered.setdefault(path, []).append(number)
    return result


def percent(covered: int, total: int) -> float:
    return 100.0 * covered / total if total else 100.0


def format_ranges(numbers: list[int]) -> str:
    ranges: list[list[int]] = []
    for number in numbers:
        if ranges and number == ranges[-1][1] + 1:
            ranges[-1][1] = number
        else:
            ranges.append([number, number])
    return ", ".join(str(start) if start == end else f"{start}-{end}" for start, end in ranges)


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base", required=True, help="Revision the change is compared with, for example origin/main.")
    parser.add_argument(
        "--report", required=True, type=Path,
        help="Cobertura report. Merge several reports with ReportGenerator first, because the branches of one line "
             "can be covered in different reports and this script does not add them up.")
    parser.add_argument("--min-lines", type=float, required=True, help="Minimum line coverage of the changed lines in percent.")
    parser.add_argument("--min-branches", type=float, required=True, help="Minimum branch coverage of the changed lines in percent.")
    parser.add_argument("--repo-root", type=Path, default=Path.cwd())
    args = parser.parse_args(argv)

    repo_root = args.repo_root.resolve()
    diff = subprocess.run(
        ["git", "-c", "core.quotePath=false", "diff", "--unified=0", "--no-color", "--no-ext-diff", f"{args.base}...HEAD"],
        cwd=repo_root, check=True, capture_output=True, text=True).stdout
    coverage = read_report(args.report, repo_root)

    result = measure(changed_lines(diff), coverage)
    if result.total_lines == 0:
        print("The change adds or modifies no coverable line.")
        return 0

    line_percent = percent(result.covered_lines, result.total_lines)
    branch_percent = percent(result.covered_branches, result.total_branches)
    print(f"Changed lines:    {line_percent:.1f} % ({result.covered_lines}/{result.total_lines}), minimum {args.min_lines:g} %")
    print(f"Changed branches: {branch_percent:.1f} % ({result.covered_branches}/{result.total_branches}), minimum {args.min_branches:g} %")
    for path, numbers in result.uncovered.items():
        print(f"  not covered: {path}: {format_ranges(numbers)}")

    failed = line_percent < args.min_lines or branch_percent < args.min_branches
    if failed:
        print("The coverage of the changed lines is below the minimum.")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
