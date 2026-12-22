"""Summarizes the chunks written by stream.py, in the style of k6's own summary. Exits with 99 if a threshold failed.

  summarize.py <folder> <options.json from k6 inspect>

Works on an unfinished run too, e.g. after the machine was lost: download its chunks from S3 and run this on them.
Counts how often each value occurs instead of keeping them all, so memory doesn't grow with the length of the run.
"""
import csv
import glob
import gzip
import json
import operator
import os
import re
import sys
from collections import Counter, defaultdict

TRENDS = ('http_req_duration', 'matchmaking_wait', 'match_cycle')
COUNTERS = ('players', 'iterations', 'equips', 'items_claimed', 'match_timeouts', 'queue_timeouts', 'unexpected_conflicts')
OPERATORS = {'<': operator.lt, '<=': operator.le, '>': operator.gt, '>=': operator.ge, '==': operator.eq, '!=': operator.ne}


class Trend:
    def __init__(self):
        self.values = Counter()  # milliseconds, to 0.01

    def percentile(self, percent):
        remaining = percent / 100 * sum(self.values.values())
        for value in sorted(self.values):
            remaining -= self.values[value]
            if remaining <= 0:
                return value
        return max(self.values, default=0)

    def stats(self):
        count = sum(self.values.values())
        average = sum(value * n for value, n in self.values.items()) / count if count else 0
        return {'avg': average, 'min': min(self.values, default=0), 'med': self.percentile(50),
                'max': max(self.values, default=0), 'p(90)': self.percentile(90), 'p(95)': self.percentile(95),
                'p(99)': self.percentile(99)}


def format_ms(ms):
    return f'{ms / 1000:.2f}s' if ms >= 1000 else f'{ms:.2f}ms'


def main():
    trends = defaultdict(Trend)
    counts = Counter()
    checks = defaultdict(Counter)
    failures = Counter()
    first, last, max_vus = None, None, 0

    for path in sorted(glob.glob(os.path.join(sys.argv[1], '*.csv.gz'))):
        with gzip.open(path, 'rt', newline='') as chunk:
            for metric, timestamp, value, name, status in csv.reader(chunk):
                value, timestamp = float(value), int(timestamp)
                first = timestamp if first is None else min(first, timestamp)
                last = timestamp if last is None else max(last, timestamp)
                if metric in TRENDS:
                    trends[metric].values[round(value, 2)] += 1
                    if metric == 'http_req_duration':
                        trends[f'{metric}{{name:{name}}}'].values[round(value, 2)] += 1
                elif metric == 'http_req_failed':
                    failures[f'{name}: {status if status not in ("", "0") else "no response"}'] += 1
                elif metric == 'checks':
                    checks[name]['passed' if value else 'failed'] += 1
                elif metric == 'vus':
                    max_vus = max(max_vus, int(value))
                else:
                    counts[metric] += int(value)

    if first is None:
        sys.exit('No results')
    seconds = max(last - first, 1)
    requests = sum(trends['http_req_duration'].values.values())
    failed = sum(failures.values())

    with open(sys.argv[2]) as options:
        thresholds = json.load(options).get('thresholds') or {}
    all_passed = True
    print('THRESHOLDS')
    for metric, rules in sorted(thresholds.items()):
        for rule in rules if isinstance(rules, list) else rules['thresholds']:
            stat, compare, limit = re.fullmatch(r'\s*(.+?)\s*(<=|>=|==|!=|<|>)\s*([\d.]+)\s*', rule).groups()
            if stat == 'count':
                actual, shown = counts[metric], f'{counts[metric]}'
            elif stat == 'rate' and metric == 'http_req_failed':
                actual = failed / requests if requests else 0
                shown = f'{actual:.4%}'
            else:
                actual = trends[metric].stats()[stat]
                shown = format_ms(actual)
            passed = OPERATORS[compare](actual, float(limit))
            all_passed = all_passed and passed
            print(f"  {'✓' if passed else '✗'} {metric} '{rule}' {stat}={shown}")

    print('\nCHECKS')
    for name, results in sorted(checks.items()):
        print(f"  {'✗' if results['failed'] else '✓'} {name}: {results['passed']} passed, {results['failed']} failed")

    print('\nTIMINGS')
    for name in sorted(trends):
        stats = ' '.join(f'{stat}={format_ms(value):<9}' for stat, value in trends[name].stats().items())
        print(f'  {name:.<42}: {stats}')

    print('\nTOTALS')
    print(f"  {'duration':.<24}: {seconds // 3600}h{seconds % 3600 // 60:02}m{seconds % 60:02}s")
    print(f"  {'http_reqs':.<24}: {requests} ({requests / seconds:.1f}/s)")
    print(f"  {'http_req_failed':.<24}: {failed} ({failed / requests if requests else 0:.4%})")
    for reason, count in failures.most_common():
        print(f'    {reason}: {count}')
    print(f"  {'parties at peak':.<24}: {max_vus}")
    for name in COUNTERS:
        print(f'  {name:.<24}: {counts[name]}')

    sys.exit(0 if all_passed else 99)


main()
