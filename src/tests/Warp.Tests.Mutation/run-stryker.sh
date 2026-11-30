#!/usr/bin/env bash
# Runs Stryker over the SQLite runners (Warp.Tests.Mutation) AND the Category=NoDb tests of Warp.Tests.
#
# Why a wrapper: Stryker 5.2's MTP runner applies test-case-filter itself and supports only FullyQualifiedName,
# Name, DisplayName and ClassName (a trait filter needs the MTP '--filter' option, which xUnit v3 does not
# have), and it has no way to pass '--filter-trait' to the test app. So this script asks xUnit for the NoDb
# tests, turns their classes into a FullyQualifiedName filter, checks that the filter selects exactly the NoDb
# tests (no DB test, so no container ever starts), and hands it to Stryker. The configs' own test-case-filter
# selects only the SQLite runners, so a bare 'dotnet stryker' never runs a DB test either.
#
# Usage (from anywhere): run-stryker.sh [dotnet stryker options...]
#   run-stryker.sh --break-at 0 -m "**/Services/MetricTiers.cs"
#   run-stryker.sh --config-file stryker-config.worker.json --break-at 0
set -euo pipefail

cd "$(dirname "$0")"

tests_project=../Warp.Tests/Warp.Tests.csproj
tests_dll=../Warp.Tests/bin/Debug/net10.0/Warp.Tests.dll
out_dir=StrykerOutput
mkdir -p "$out_dir"

echo "Building Warp.Tests (net10.0) to list its NoDb tests..."
dotnet build "$tests_project" -f net10.0 -c Debug -v q -nologo

# Fully qualified test names, theory arguments stripped ('Ns.Class.Method(x: 1)' -> 'Ns.Class.Method').
list_tests() {
  dotnet "$tests_dll" --list-tests --no-progress "$@" \
    | sed -n 's/^  \(Warp\.Tests\.[^(]*\).*$/\1/p'
}

list_tests --filter-trait "Category=NoDb" > "$out_dir/nodb-tests.txt"
list_tests > "$out_dir/all-tests.txt"

# 'Ns.Class.' per NoDb class; the trailing dot keeps 'FooTests' from matching 'FooTestsBase'.
sed 's/\.[^.]*$/./' "$out_dir/nodb-tests.txt" | sort -u > "$out_dir/nodb-classes.txt"

nodb_count=$(wc -l < "$out_dir/nodb-tests.txt" | tr -d ' ')
class_count=$(wc -l < "$out_dir/nodb-classes.txt" | tr -d ' ')
# Same 'contains' semantics as Stryker's FullyQualifiedName~ filter.
selected_count=$(grep -c -F -f "$out_dir/nodb-classes.txt" "$out_dir/all-tests.txt" || true)

if [ "$nodb_count" -eq 0 ]; then
  echo "error: no Category=NoDb tests listed; is Warp.Tests built?" >&2
  exit 1
fi

if [ "$selected_count" -ne "$nodb_count" ]; then
  echo "error: the class filter selects $selected_count tests but $nodb_count are Category=NoDb." >&2
  echo "A class mixes NoDb and DB tests, or a class name is a prefix of another; running it could start containers." >&2
  grep -F -f "$out_dir/nodb-classes.txt" "$out_dir/all-tests.txt" | sort > "$out_dir/selected-tests.txt"
  sort "$out_dir/nodb-tests.txt" | comm -13 - "$out_dir/selected-tests.txt" >&2
  exit 1
fi

filter="FullyQualifiedName~Warp.Tests.Mutation.|$(sed 's/^/FullyQualifiedName~/' "$out_dir/nodb-classes.txt" | paste -sd'|' -)"
printf '%s\n' "$filter" > "$out_dir/test-case-filter.txt"
echo "NoDb: $nodb_count tests in $class_count classes, plus the SQLite runners (filter in $out_dir/test-case-filter.txt)."

exec dotnet stryker --test-case-filter "$filter" "$@"
