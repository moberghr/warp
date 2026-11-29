#!/usr/bin/env bash
# Turns the first-chance exception tallies of a traced Performance run (trace_exceptions) into markdown, one
# block per benchmark case and side.
#
#   perf-exception-tally.sh "<heading>" <bench dir holding base/ and head/>
#
# The tally (ExceptionTally, src/benchmarks/Warp.ServerBenchmarks/Infrastructure) prints from the fixture's
# DisposeAsync, inside BenchmarkDotNet's child process. BDN's host echoes every line its child writes to its
# loggers, so the lines are in the job log and in the log file BDN writes to the root of its artifacts
# directory (bench/<side>/*.log). Each case runs in a child of its own, after a "// Benchmark: <case>" line,
# so a tally line belongs to the last such line before it. BDN's own "// Exceptions: N" line, when present,
# is kept beside it.
set -uo pipefail

heading="$1"
bench="$2"

for side in base head; do
  echo "### 🔬 $heading · $side"
  echo

  logs=$(find "$bench/$side" -maxdepth 1 -name '*.log' 2>/dev/null | sort)
  if [ -z "$logs" ]; then
    echo "No BenchmarkDotNet log: this side did not run (record mode, or its build failed). See the job log."
    echo
    continue
  fi

  # shellcheck disable=SC2086 # one path per line, none with spaces (BDN names them after the benchmark)
  awk '
    function flush() {
      if (bench == "") { return }
      print "**" bench "**"
      print ""
      if (n == 0) {
        print "_No tally line: tracing was off, or the case ended before its cleanup ran._"
      } else {
        print "```"
        for (i = 1; i <= n; i++) { print lines[i] }
        print "```"
      }
      print ""
      bench = ""; n = 0
    }
    /^\/\/ Benchmark: / { flush(); bench = substr($0, 15); next }
    /^\/\/ first-chance / || /^\/\/ Exceptions/ { if (bench != "") { lines[++n] = $0 } }
    END { flush() }
  ' $logs
done
