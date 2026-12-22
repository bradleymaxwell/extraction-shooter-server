"""Reads k6's CSV output from stdin while the test runs, and keeps only the measurements summarize.py reports.

Writes them to compressed chunks in a folder, and uploads each finished chunk to S3, so k6 doesn't have to hold the
results in memory and a crash loses a few minutes at most.

  stream.py <folder> <s3 url> [seconds per chunk]
"""
import csv
import gzip
import os
import subprocess
import sys
import threading
import time

METRICS = {
    'http_req_duration', 'http_req_failed', 'checks', 'iterations', 'vus',
    'matchmaking_wait', 'match_cycle', 'players', 'items_claimed', 'equips',
    'match_timeouts', 'queue_timeouts', 'unexpected_conflicts',
}


def upload_finished(folder, url, uploaded):
    """Uploads the chunks not uploaded yet. One that fails is tried again with the next."""
    for name in sorted(os.listdir(folder)):
        if name.endswith('.csv.gz') and name not in uploaded:
            result = subprocess.run(['aws', 's3', 'cp', '--only-show-errors', os.path.join(folder, name), f'{url}/{name}'])
            if result.returncode == 0:
                uploaded.add(name)


def main():
    folder, url = sys.argv[1], sys.argv[2]
    chunk_seconds = int(sys.argv[3]) if len(sys.argv) > 3 else 300
    uploaded = set()
    upload = None

    rows = csv.reader(sys.stdin)
    header = next(rows, None)
    if header is None:
        return
    column = {name: i for i, name in enumerate(header)}
    metric, value, timestamp = column['metric_name'], column['metric_value'], column['timestamp']
    name, check, status = column['name'], column['check'], column['status']

    number = 0
    end_of_input = False
    while not end_of_input:
        number += 1
        path = os.path.join(folder, f'{number:05}.csv.gz')
        chunk_ends = time.monotonic() + chunk_seconds
        # Named .part until it's complete, so it isn't uploaded before.
        with gzip.open(path + '.part', 'wt', newline='', compresslevel=5) as chunk:
            writer = csv.writer(chunk)
            end_of_input = True
            for row in rows:
                if row[metric] not in METRICS:
                    continue
                # One row per request is enough: http_req_duration has them all, so only actual failures are kept.
                if row[metric] == 'http_req_failed' and float(row[value]) == 0:
                    continue
                writer.writerow((row[metric], row[timestamp], round(float(row[value]), 3), row[name] or row[check], row[status]))
                if time.monotonic() >= chunk_ends:
                    end_of_input = False
                    break
        os.rename(path + '.part', path)

        # In the background, so k6 never waits for an upload.
        if upload is None or not upload.is_alive():
            upload = threading.Thread(target=upload_finished, args=(folder, url, uploaded))
            upload.start()

    upload.join()
    upload_finished(folder, url, uploaded)
    if len(uploaded) < number:
        print(f'{number - len(uploaded)} result chunks could not be uploaded', file=sys.stderr)


try:
    main()
finally:
    # Whatever went wrong here, keep reading: k6 would hang on a pipe nobody empties.
    for _ in sys.stdin.buffer:
        pass
