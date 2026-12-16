#!/bin/sh
# Measures the cycles between feature folders in each layer and prints the report as Markdown.
#
# The measurement is part of the architecture test FeatureDependencyTests. It reads the built assemblies of Api,
# Application, Infrastructure and Reviewing with reflection, so the script builds the test project first. The report
# lists, per layer, the features, the references between them, the features in the largest cycle, the pairs of
# features that reference each other, and the references against the order of the features that the test computes.
#
# Usage: scripts/measure-feature-cycles.sh [report-file]
set -eu

ROOT=$(cd "$(dirname "$0")/.." && pwd)
REPORT=${1:-"$ROOT/artifacts/feature-cycles.md"}
mkdir -p "$(dirname "$REPORT")"

# The test runs in its own output folder, so a relative path has to be resolved here.
REPORT="$(cd "$(dirname "$REPORT")" && pwd)/$(basename "$REPORT")"

# The test writes to a new file, so a failed build keeps the report of the previous run.
NEW_REPORT="$REPORT.new"
rm -f "$NEW_REPORT"

# The test fails when a layer has fewer cycles than its baseline, and still writes the report in that case. Its output
# goes to standard error, so standard output holds the report alone.
FEATURE_CYCLES_REPORT="$NEW_REPORT" dotnet test "$ROOT/tests/MeisterDev.ProPR.Api.Tests/MeisterDev.ProPR.Api.Tests.csproj" \
    --filter "FullyQualifiedName~FeatureDependencyTests.TheCyclesOfEachLayer_DoNotGrow" --nologo >&2 || true

if [ ! -f "$NEW_REPORT" ]; then
    echo "measure-feature-cycles: the test wrote no report; see the test output above." >&2
    exit 1
fi

mv "$NEW_REPORT" "$REPORT"
cat "$REPORT"
