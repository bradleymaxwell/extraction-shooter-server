#!/bin/bash
# One k6 run against BASE_URL, with its measurements uploaded to RAW_URL/<start time>/ while it runs (stream.py), and
# the summary (summarize.py) and full output to RESULTS_URL/<start time>/ at the end. Started by loadtest.sh; the
# variables come from /etc/loadtest.env.
set -uo pipefail
trap '' INT # Stopping early interrupts k6, not this script, which still uploads the results.

cd "$(dirname "$0")/.."
name=$(date -u +%Y-%m-%d-%H%M%S)
results=$(mktemp -d)
mkdir "$results/raw"

mkfifo "$results/k6.csv"
python3 ec2/stream.py "$results/raw" "$RAW_URL/$name" < "$results/k6.csv" &
stream=$!

echo "Run $name against $BASE_URL: ${*:-defaults}" | tee "$results/k6-output.txt"
# k6's own summary and thresholds are off: for those it keeps every measurement in memory until the end.
# In a subshell that takes interrupts again: k6 would inherit the ignored one.
(trap - INT; exec k6 run --no-color --summary-mode=disabled --no-thresholds --out csv="$results/k6.csv" \
  -e BASE_URL="$BASE_URL" "$@" scenario.js) 2>&1 | tee -i -a "$results/k6-output.txt"
status=${PIPESTATUS[0]}

# If k6 failed before opening its output, stream.py is still waiting for it: opening it here lets it finish.
: <> "$results/k6.csv"
wait "$stream"
rm "$results/k6.csv"

k6 inspect scenario.js > "$results/options.json"
{ head -1 "$results/k6-output.txt"; echo; python3 ec2/summarize.py "$results/raw" "$results/options.json"; } 2>&1 | tee -i "$results/k6-summary.txt"
summary_status=${PIPESTATUS[0]}

for file in k6-summary.txt k6-output.txt; do
  aws s3 cp --only-show-errors "$results/$file" "$RESULTS_URL/$name/$file"
done && echo "Results: $RESULTS_URL/$name/"
rm -r "$results"
[ "$status" -ne 0 ] && exit "$status"
exit "$summary_status" # 99: a threshold failed
