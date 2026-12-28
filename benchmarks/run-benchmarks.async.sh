#!/usr/bin/env bash
# Builds NetDecorator.Benchmarks (Release) and runs the asynchronous
# BenchmarkDotNet suite (AsyncDecoratorBenchmarks: one FormatReceiptAsync
# call per benchmark), capturing the console output to a timestamped
# .async.md report.
#
# Usage (from anywhere):  bash benchmarks/run-benchmarks.async.sh [extra BDN args...]
# Examples:
#   bash benchmarks/run-benchmarks.async.sh
#   bash benchmarks/run-benchmarks.async.sh --job short
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
PROJECT="${REPO_ROOT}/benchmarks/NetDecorator.Benchmarks/NetDecorator.Benchmarks.csproj"

mkdir -p "${REPO_ROOT}/benchmarks/results"
STAMP="$(date +%Y-%m-%dT%H-%M-%S)"
LOG_FILE="${REPO_ROOT}/benchmarks/results/benchmarks-${STAMP}.async.md"

cd "${REPO_ROOT}"

echo "Building benchmarks (Release)..."
dotnet build-server shutdown >/dev/null 2>&1 || true
dotnet build "${PROJECT}" -c Release --nologo

echo "Running async benchmarks, output to: ${LOG_FILE}"
# Extra args are forwarded to BenchmarkDotNet (e.g. --filter, --job).
# pipefail (above) makes the script exit non-zero if the benchmarks fail.
# Without --filter BenchmarkDotNet prompts interactively, so default to
# the async class when the caller did not pass a filter of their own.
if [[ "$*" == *"--filter"* ]]; then
    dotnet run --project "${PROJECT}" -c Release --no-build -- "$@" 2>&1 | tee "${LOG_FILE}"
else
    dotnet run --project "${PROJECT}" -c Release --no-build -- --filter "*Benchmarks.AsyncDecoratorBenchmarks*" "$@" 2>&1 | tee "${LOG_FILE}"
fi
