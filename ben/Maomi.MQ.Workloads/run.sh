#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
# Keep stderr and partial results on failure. Never reuse an existing result directory.
dest=${1:-"workload-$(date +%Y%m%d-%H%M%S)"}
mkdir -- "$dest"
out=$(cd "$dest" && pwd)
cp "${2:-$here/matrix.txt}" "$out/matrix.txt"
work=$(mktemp -d)
project="maomiload-$(basename "$work" | tr -dc 'a-z0-9')-$$"
compose() {
    docker compose -p "$project" -f "$work/kafka.yaml" -f "$work/workloads.yaml" "$@"
}
cleanup() {
    if ! compose down -v -t 12; then
        echo "Check compose project $project in $work" >&2
        return 1
    fi
    rm -rf -- "$work"
}
cp "$here/../../tests/infrastructure/cluster/kafka.yaml" "$here/workloads.yaml" "$work/"
trap cleanup EXIT
if [[ -n "${MAOMI_WORKLOAD_CLIENT:-}" ]]; then
    cp -R "$MAOMI_WORKLOAD_CLIENT" "$work/client"
else
    dotnet publish "$here/Maomi.MQ.Workloads.csproj" -c Release -p:UseAppHost=false -o "$work/client"
fi
compose run -T --rm --no-deps runner selftest
compose up -d --wait --wait-timeout 150 k1 k2 k3 stream
while read -r tag args || [[ -n "$tag" ]]; do
    [[ -z "$tag" || "$tag" == \#* ]] && continue
    [[ "$tag" =~ ^[a-z0-9]+-[0-9]+$ && ! -e "$out/$tag.json" ]] || exit 2
    read -ra argv <<< "$args"
    echo "$tag $args"
    if ! compose run -T --rm --no-deps runner "${argv[@]}" </dev/null >"$out/$tag.json" 2>"$out/$tag.log"; then
        cat "$out/$tag.log" >&2
        exit 1
    fi
done < "$out/matrix.txt"
python3 "$here/report.py" "$out"
