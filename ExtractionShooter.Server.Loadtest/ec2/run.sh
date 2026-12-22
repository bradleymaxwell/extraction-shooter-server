#!/bin/bash
# One k6 run against BASE_URL, with its summary and full output uploaded to RESULTS_URL/<start time>/. Started by
# loadtest.sh; both variables come from /etc/loadtest.env.
set -uo pipefail
trap '' INT # Stopping early interrupts k6, not this script, which still uploads the results.

cd "$(dirname "$0")/.."
name=$(date -u +%Y-%m-%d-%H%M%S)
results=$(mktemp -d)

echo "Run $name against $BASE_URL: ${*:-defaults}" | tee "$results/k6-output.txt"
# In a subshell that takes interrupts again: k6 would inherit the ignored one.
(trap - INT; exec k6 run --no-color --summary-trend-stats="avg,min,med,max,p(90),p(95),p(99)" \
  -e BASE_URL="$BASE_URL" "$@" scenario.js) 2>&1 | tee -i -a "$results/k6-output.txt"
status=${PIPESTATUS[0]}

# The summary is the same output without the progress lines.
grep -vE '^(running \(|parties +.*\[)' "$results/k6-output.txt" | cat -s > "$results/k6-summary.txt"
aws s3 cp --recursive --only-show-errors "$results" "$RESULTS_URL/$name/" && echo "Results: $RESULTS_URL/$name/"
rm -r "$results"
exit "$status" # 99: a threshold failed
