#!/bin/bash
# The `loadtest` command on the k6 instance (LoadTestStack): starts a run, then follows its output. Arguments go to k6:
#   loadtest -e PARTIES=500 -e RAMP=2m -e HOLD=10m
# The run is a systemd unit, so Ctrl+C or a dropped session only stops the following. Without arguments while a run is
# going: follow it again. To stop the run itself: sudo systemctl stop loadtest
set -euo pipefail

if systemctl is-active --quiet loadtest; then
  if [ $# -gt 0 ]; then
    echo "A run is already going. Follow it with: loadtest   Stop it with: sudo systemctl stop loadtest" >&2
    exit 1
  fi
else
  # SIGINT makes k6 stop early; the results are still summarized and uploaded, which takes minutes after a long run.
  sudo systemd-run --quiet --collect --unit=loadtest --uid=loadtest \
    --property=EnvironmentFile=/etc/loadtest.env --property=LimitNOFILE=250000 \
    --property=KillSignal=SIGINT --property=TimeoutStopSec=15min \
    /opt/loadtest/ec2/run.sh "$@"
fi

# Follow this run's output from its start, until it ends.
invocation=$(systemctl show --property=InvocationID --value loadtest)
sudo journalctl --output=cat --follow --lines=all "_SYSTEMD_INVOCATION_ID=$invocation" &
trap 'sudo kill $! 2>/dev/null || true' EXIT
while systemctl is-active --quiet loadtest; do sleep 2; done
sleep 1
