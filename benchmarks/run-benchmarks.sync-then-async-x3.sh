#!/usr/bin/env bash
# Runs the sync and async benchmark suites three times each, sequentially:
#   cycle 1: sync, async
#   cycle 2: sync, async
#   cycle 3: sync, async
# Each run goes through the per-class scripts (DefaultJob unless arguments
# say otherwise) and writes its own timestamped report:
#   benchmarks/results/benchmarks-<yyyy-MM-ddTHH-mm-ss>.sync.md
#   benchmarks/results/benchmarks-<yyyy-MM-ddTHH-mm-ss>.async.md
# Afterwards, take each benchmark's Median across the three runs of its
# class (and discard rows flagged MultimodalDistribution).
#
# Usage:  bash benchmarks/sync-then-async-x3.sh [extra BDN args...]
# Example: bash benchmarks/sync-then-async-x3.sh --job medium
#
# Leave the machine plugged in and otherwise idle for the whole run
# (~1 h at DefaultJob, ~20-25 min with --job medium). Extra arguments are
# forwarded to both per-class scripts (e.g. --job).
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

for cycle in 1 2 3; do
    echo "=== Cycle ${cycle}/3: sync ==="
    bash "${SCRIPT_DIR}/run-benchmarks.sync.sh" "$@"
    echo "=== Cycle ${cycle}/3: async ==="
    bash "${SCRIPT_DIR}/run-benchmarks.async.sh" "$@"
    if [[ "${cycle}" -lt 3 ]]; then
        echo "Pausing 60s between cycles (let the machine settle)..."
        sleep 60
    fi
done

echo "All 3 cycles complete. Reports in: ${SCRIPT_DIR}/results/"
