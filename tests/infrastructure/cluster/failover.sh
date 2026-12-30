#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "$0")"
case "${1:-}" in
  kafka) system=kafka; services=(k1 k2 k3) ;;
  pulsar) system=pulsar; services=(p1 p2) ;;
  *) echo 'Use ./failover.sh kafka or ./failover.sh pulsar' >&2; exit 2 ;;
esac

# Only containers in the freshly created Compose project can be stopped.
project="maomi-lab-${system}-${RANDOM}-$$"
compose() { docker compose -p "$project" -f "$system.yaml" --profile test "$@"; }
cleanup() {
  if [[ $? != 0 ]]; then compose logs --tail 15 || true; fi
  compose logs probe || true
  compose down -v -t 8
}
[[ -e publish/Probe.dll ]] || { echo 'Publish Probe into ./publish first' >&2; exit 1; }
trap cleanup EXIT
compose up -d --wait --wait-timeout 180 "${services[@]}"
compose up -d --no-deps probe
probe_id=$(compose ps -q probe)
for action in stop start; do
  for i in {1..180}; do
    if node=$(docker exec "$probe_id" cat "/tmp/$action" 2>/dev/null); then break; fi
    [[ $(docker inspect -f '{{.State.Running}}' "$probe_id") == true ]] || exit 1
    sleep 1
  done
  case "$system/$node" in
    kafka/k[123]|pulsar/p[12]) ;;
    *) echo 'Unexpected node' >&2; exit 1 ;;
  esac
  if [[ "$action" == stop ]]; then
    failed_node="$node"
    compose kill -s SIGKILL "$node"
  else
    [[ "$node" == "$failed_node" ]]
    compose start "$node"
  fi
  docker exec "$probe_id" touch "/tmp/$action.done"
done
[[ $(timeout 180 docker wait "$probe_id") == 0 ]]
