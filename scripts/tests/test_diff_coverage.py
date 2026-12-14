import os
import subprocess
import sys
import tempfile
import unittest
from xml.sax.saxutils import quoteattr
from pathlib import Path


SCRIPT = Path(__file__).resolve().parents[1] / "diff_coverage.py"


class DiffCoverageTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.repo = Path(self.temp.name).resolve()
        # Git sets GIT_DIR and GIT_INDEX_FILE for a hook. Inherited by these tests, the variables would point every git
        # command of the temporary repository at the repository that runs the hook.
        self.env = {key: value for key, value in os.environ.items() if not key.startswith("GIT_")}
        self.source = self.repo / "src" / "Sample.cs"
        self.source.parent.mkdir()
        self.source.write_text("".join(f"line {number}\n" for number in range(1, 11)))
        self.git("init", "-q")
        self.git("config", "user.name", "Coverage Test")
        self.git("config", "user.email", "coverage@example.invalid")
        self.git("config", "commit.gpgsign", "false")
        self.git("config", "tag.gpgsign", "false")
        self.git("config", "core.hooksPath", "/dev/null")
        self.git("add", ".")
        self.git("commit", "-qm", "Initial source")
        self.git("tag", "base")

    def git(self, *args):
        return subprocess.check_output(["git", *args], cwd=self.repo, env=self.env, text=True)

    def change_lines(self, *numbers):
        lines = self.source.read_text().splitlines()
        for number in numbers:
            lines[number - 1] = f"changed {number}"
        self.source.write_text("\n".join(lines) + "\n")
        self.git("commit", "-qam", "Change lines")

    def write_report(self, lines, filename=None, source=None):
        filename = filename or str(self.source)
        source_element = f"<sources><source>{source}</source></sources>" if source else ""
        line_elements = "".join(
            f'<line number="{number}" hits="{hits}"'
            + (f' branch="True" condition-coverage="x ({branch[0]}/{branch[1]})"' if branch else ' branch="false"')
            + "/>"
            for number, hits, branch in lines)
        report = self.repo / "coverage.xml"
        report.write_text(
            f'<coverage>{source_element}<packages><package><classes><class filename={quoteattr(filename)}>'
            f"<lines>{line_elements}</lines></class></classes></package></packages></coverage>")
        return report

    def run_check(self, report, min_lines=80, min_branches=70, cwd=None):
        return subprocess.run(
            [sys.executable, str(SCRIPT), "--base", "base", "--report", str(report),
             "--min-lines", str(min_lines), "--min-branches", str(min_branches), "--repo-root", str(self.repo)],
            cwd=cwd or self.repo, env=self.env, text=True, capture_output=True)

    def add_file(self, relative_path, lines):
        path = self.repo / relative_path
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text("".join(f"{line}\n" for line in lines))
        self.git("add", ".")
        self.git("commit", "-qm", "Add file")
        return path

    def test_covered_changed_lines_pass(self):
        self.change_lines(2, 3)
        report = self.write_report([(2, 1, None), (3, 4, (2, 2)), (5, 0, None)])

        result = self.run_check(report)

        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertIn("100.0 % (2/2)", result.stdout)

    def test_uncovered_changed_lines_fail_and_name_the_lines(self):
        self.change_lines(2, 3, 4)
        report = self.write_report([(2, 1, None), (3, 0, None), (4, 0, None)])

        result = self.run_check(report)

        self.assertEqual(1, result.returncode)
        self.assertIn("src/Sample.cs: 3-4", result.stdout)

    def test_uncovered_branches_of_changed_lines_fail(self):
        self.change_lines(2)
        report = self.write_report([(2, 1, (1, 4))])

        result = self.run_check(report)

        self.assertEqual(1, result.returncode)
        self.assertIn("25.0 % (1/4)", result.stdout)

    def test_unchanged_uncovered_lines_do_not_count(self):
        self.change_lines(2)
        report = self.write_report([(2, 1, None), (7, 0, None), (8, 0, (0, 2))])

        result = self.run_check(report)

        self.assertEqual(0, result.returncode, result.stdout)

    def test_change_without_coverable_lines_passes(self):
        self.change_lines(9)
        report = self.write_report([(2, 0, None)])

        result = self.run_check(report)

        self.assertEqual(0, result.returncode)
        self.assertIn("no coverable line", result.stdout)

    def test_relative_file_name_resolves_against_the_report_source(self):
        self.change_lines(2)
        report = self.write_report([(2, 0, None)], filename="Sample.cs", source=str(self.repo / "src"))

        result = self.run_check(report)

        self.assertEqual(1, result.returncode)
        self.assertIn("src/Sample.cs: 2", result.stdout)

    def test_relative_report_source_resolves_against_the_repository_root(self):
        self.change_lines(2)
        report = self.write_report([(2, 0, None)], filename="Sample.cs", source="src")
        outside = Path(self.temp.name) / "outside"
        outside.mkdir()

        result = self.run_check(report, cwd=outside)

        self.assertEqual(1, result.returncode, result.stdout + result.stderr)
        self.assertIn("src/Sample.cs: 2", result.stdout)

    def test_a_file_with_a_non_ascii_name_counts(self):
        path = self.add_file("src/Café.cs", ["line 1"])
        self.git("tag", "-f", "base")
        path.write_text("line 1\nchanged 2\n")
        self.git("commit", "-qam", "Change the file")
        report = self.write_report([(2, 0, None)], filename=str(path))

        result = self.run_check(report)

        self.assertEqual(1, result.returncode, result.stdout + result.stderr)
        self.assertIn("src/Café.cs: 2", result.stdout)

    def test_an_added_line_starting_with_two_plus_signs_does_not_end_the_file(self):
        lines = self.source.read_text().splitlines()
        lines[1] = "++ counter;"
        lines[7] = "changed 8"
        self.source.write_text("\n".join(lines) + "\n")
        self.git("commit", "-qam", "Change lines")
        report = self.write_report([(2, 1, None), (8, 0, None)])

        result = self.run_check(report)

        self.assertEqual(1, result.returncode, result.stdout + result.stderr)
        self.assertIn("src/Sample.cs: 8", result.stdout)


if __name__ == "__main__":
    unittest.main()
