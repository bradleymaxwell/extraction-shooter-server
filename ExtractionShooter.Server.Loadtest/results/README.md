# Load test results

One folder per run: `YYYY-MM-DD-NN-short-description` (NN orders runs on the same day). Each holds:

- `README.md`: what was tested (commit, config, command, machine), the headline numbers and notes.
- `k6-summary.txt`: k6's end-of-run output.
- any extra samples captured during the run (queue depth, resource usage).

Use `-e K6_SUMMARY_TREND_STATS="avg,min,med,max,p(90),p(95),p(99)"` so the summary includes p99.
This folder is excluded from the k6 image by `.dockerignore`.
