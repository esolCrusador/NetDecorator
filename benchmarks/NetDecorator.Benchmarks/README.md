# NetDecorator.Benchmarks

BenchmarkDotNet suite contrasting raw calls, a `DispatchProxy` reflection
proxy, and Roslyn-generated `NetDecorator` wrappers (no-op, metrics,
tracing with/without an `ActivityListener`, and opt-in argument logging).
`[MemoryDiagnoser]` reports allocations alongside mean time.

The same seven scenarios are measured twice, once per call shape:

- `SyncDecoratorBenchmarks` — a single synchronous
  `CalculateTotal(3, 12.5m)` call per benchmark. The method allocates
  nothing itself, so `DirectCall` and `NetDecorator_NoOp` cleanly show
  0 B while the proxy shows its argument-boxing cost.
- `AsyncDecoratorBenchmarks` — a single asynchronous
  `FormatReceiptAsync(42, "Ada")` call per benchmark, returned as
  `Task<string>` so BenchmarkDotNet awaits it natively (no
  `.Result`-style blocking).

## Running

From the repository root (Release is required by BenchmarkDotNet).
`--filter "*"` runs both classes (one summary table per class):

```powershell
dotnet run --project benchmarks/NetDecorator.Benchmarks -c Release -- --filter "*"
```

Fast local runs with the ShortRun job (allocations stay reliable;
timings are indicative only):

```powershell
dotnet run --project benchmarks/NetDecorator.Benchmarks -c Release -- --job short --filter "*"
```

To run just one class, anchor the filter with the namespace dot —
`*Benchmarks.SyncDecoratorBenchmarks*`. A bare `*SyncDecoratorBenchmarks*`
also matches the async class, since "Async…" contains "sync…"
(case-insensitive glob).

Run a single benchmark (the filter is a glob over benchmark names):

```powershell
dotnet run --project benchmarks/NetDecorator.Benchmarks -c Release -- --filter "*NetDecorator_NoOp*"
```

## Scripts (Git Bash)

`benchmarks/run-benchmarks.sync.sh` and `benchmarks/run-benchmarks.async.sh`
build in Release, run only their class, and save the output to
`benchmarks/results/benchmarks-<yyyy-MM-ddTHH-mm-ss>.sync.md` /
`.async.md` respectively. Extra BenchmarkDotNet args (`--job short`,
`--filter ...`) are forwarded:

```bash
bash benchmarks/run-benchmarks.sync.sh
bash benchmarks/run-benchmarks.async.sh --job short
```

For publication-grade numbers, run the interleaved 3-cycle protocol
(60 s cooldown pauses between cycles to avoid thermal throttling, machine
plugged in and otherwise idle):

```bash
bash benchmarks/run-benchmarks.sync-then-async-x3.sh
```

## Results

Median values from 3× interleaved runs with 60 s cooldown pauses on
.NET 10 (Intel Core i7-1355U) are published in the
[Benchmarks section of the root README](../../README.md#benchmarks)
(individual BenchmarkDotNet reports live in `benchmarks/results/`),
including what they prove about wrapper overhead (~6 ns / 0 B sync,
~6 ns async) and guidance on tracing I/O boundaries vs tight loops.
