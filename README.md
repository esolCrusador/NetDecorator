# NetDecorator

**Real decorators, not runtime interception magic.**

NetDecorator brings the classic Gang of Four Decorator pattern to modern .NET
using compile-time Roslyn source generation. Mark a service with
`[GenerateDecorator(typeof(MyDecorator))]`, and the compiler emits an ordinary,
strongly typed C# decorator class for each implemented interface — wiring up
lifecycle hooks for OpenTelemetry tracing, logging, and metrics with zero
runtime reflection.

**No magic. Just generated C#.**

- **Zero runtime reflection** — no `DispatchProxy`, no `Reflection.Emit`, no
  dynamic proxy pipeline, and no startup codegen penalty.
- **What you see is what the compiler sees** — generated decorators are plain
  C# files you can inspect, code-review, and step through in the debugger.
- **Minimal runtime overhead** — ~6 ns and 0 B extra allocation on sync calls
  (see [Benchmarks](#benchmarks)).
- **Native AOT & trimming friendly** — neither the runtime library nor the
  generated wrappers use reflection (subject to your decorator's own code).
- **Production-tested design** — the underlying implementation has run in a
  real-world modular monolith for ~2 years as internal tracing infrastructure.

## Quick Start

Install the single NuGet package (runtime types + Roslyn source generator):

```bash
dotnet add package NetDecorator
```

```xml
<PackageReference Include="NetDecorator" Version="1.2.2" />
```

Annotate a service class and use the generated `{ServiceName}Decorated`
wrapper (e.g., `IGreeter` → `GreeterDecorated`) anywhere the interface is
consumed:

```csharp
using NetDecorator;

public interface IGreeter
{
    string Greet(string name);
}

[GenerateDecorator(typeof(TracingDecorator))]
public class Greeter : IGreeter
{
    public string Greet(string name) => $"Hello {name}";
}

// GreeterDecorated is generated at compile time and implements IGreeter:
IGreeter greeter = new GreeterDecorated(new Greeter(), new TracingDecorator());
var greeting = greeter.Greet("World");
```

Implement your decorator once by exposing a cached `ExecutionHandler` on
`IDecorator`:

```csharp
using System.Diagnostics;
using NetDecorator;

public class TracingDecorator : IDecorator
{
    private static readonly ActivitySource Source = new("MyApp");

    // Initialized once: the same handler instance is returned on every
    // call (never allocate a fresh handler per invocation).
    public ExecutionHandler ExecutionHandler { get; } = new ExecutionHandler<Activity>
    {
        OnStart = (className, methodName) => Source.StartActivity($"{className}.{methodName}"),
        OnException = (activity, _, _, exception, _) =>
        {
            activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
            activity?.AddException(exception);
        },
        OnStop = (activity, _, _) => activity?.Dispose()
    };
}
```

With `Microsoft.Extensions.DependencyInjection`, register the concrete service,
the decorator, and the generated wrapper in place of the interface. For
stateless services, prefer `AddSingleton` to avoid per-request wrapper
allocations (`AddScoped` and `AddTransient` are also supported when your
dependencies require them):

```csharp
services.AddSingleton<TracingDecorator>();
services.AddSingleton<Greeter>();
services.AddSingleton<IGreeter, GreeterDecorated>();
```

If the decorated service depends on scoped resources, register that chain as
scoped instead — never capture a scoped dependency inside a singleton wrapper.

## Why NetDecorator

Cross-cutting concerns in .NET — tracing, structured logging, metrics — are
usually implemented in one of two ways:

1. **Hand-written decorators** — clean, fast, and explicit, but tedious to keep
   in sync every time an interface changes.
2. **Runtime interception** (`DispatchProxy`, Castle DynamicProxy,
   `Reflection.Emit`, IL weavers) — removes boilerplate by introducing an
   opaque runtime layer that boxes arguments, invokes methods through
   reflection or dynamically emitted IL, complicates stack traces, and often
   conflicts with Native AOT and trimming.

NetDecorator takes a third path: **generate the hand-written GoF Decorator at
compile time.**

- **Strongly typed wrapper classes** — every generated class implements the
  target interface directly and forwards each call via normal, strongly typed
  C# method invocations.
- **No reflection or dynamic codegen** — no `MethodBase.Invoke`, no
  `object[]` argument packing on the call path, no runtime proxy generation.
- **Zero happy-path argument allocations** — optional hooks are called through
  null-conditional delegates (`?.Invoke`), so `NamedArgument` construction,
  boxing, and the `params` array are never evaluated unless a hook is actually
  registered.
- **AOT and trimming friendly by architecture** — because interception is just
  plain C# compiled ahead of time, there is nothing for the trimmer or Native
  AOT compiler to guess about in NetDecorator itself.

### Intentionally narrow scope

NetDecorator is not a general-purpose AOP framework and is not meant to hide
business logic behind interception layers. Business logic belongs explicitly in
your domain code; NetDecorator is built for cross-cutting infrastructure
concerns — distributed tracing, logging, metrics, and auditing — where the
classic Decorator pattern fits cleanly without adding framework magic.

## How it works

The `NetDecorator` NuGet package bundles two components together — no extra
analyzer package or build wiring required:

1. **Runtime library** (`IDecorator`, `ExecutionHandler`,
   `ExecutionHandler<TSession>`, `NamedArgument`,
   `GenerateDecoratorAttribute`).
2. **Roslyn source generator** (`analyzers/dotnet/cs`) that inspects classes
   marked with `[GenerateDecorator(typeof(MyDecorator))]` and emits one
   wrapper class per non-`System` interface (for example, `IGreeter` →
   `GreeterDecorated`).

### Execution hooks

Each generated method runs your decorator's hooks around the inner call:

- `OnStart(className, methodName)` — required; runs before the call and returns
  optional session state (`TSession?`, e.g., an `Activity` or timestamp).
- `OnLogArguments(state, className, methodName, arguments)` — optional; runs
  after `OnStart` for methods with parameters.
- `OnResult(state, className, methodName, result)` — optional; runs after a
  successful call that returns a value.
- `OnException(state, className, methodName, exception, arguments)` — optional;
  runs inside `catch` before rethrowing.
- `OnStop(state, className, methodName)` — required; always runs last in
  `finally`.

`ExecutionHandler<TSession>` implicitly converts to the non-generic
`ExecutionHandler` and caches the forwarding wrapper on first conversion.
Initialize `IDecorator.ExecutionHandler` once (in an auto-property initializer
or constructor) so the same handler instance is reused across every call.

### Zero-allocation optional hooks

`OnLogArguments`, `OnResult`, and `OnException` are invoked through
null-conditional calls (`?.Invoke`):

```csharp
executionHandler.OnLogArguments?.Invoke(decoratorState, nameof(Greeter), nameof(Greet), new NamedArgument("name", (object?)name));
```

When `OnLogArguments` is `null`, C# short-circuits before evaluating the
argument list — no `NamedArgument` structs, no boxing, and no `params` array
are allocated on the hot path. Enable it only where you want argument traces:

```csharp
OnLogArguments = (state, className, methodName, arguments) =>
    Console.WriteLine(string.Join(", ", arguments.Select(a => $"{a.Name}={a.Value}")))
```

The same holds for `OnResult` (when unset, the `(object?)result` conversion is
not evaluated) and
`OnException` (named arguments are only constructed inside `catch`, on the rare
exception path).

### Use cases and samples

Because every concern is just a set of hooks, one decorator can combine
concerns, and different services can use different decorators:

| Sample | Shows |
|---|---|
| [Tracing — `01-Tracing`](https://github.com/esolCrusador/NetDecorator.Samples/tree/main/samples/01-Tracing) | `ActivitySource` activity per call; exceptions tag the activity as error |
| [Logging — `02-Logging`](https://github.com/esolCrusador/NetDecorator.Samples/tree/main/samples/02-Logging) | Arguments, result, and exception logging |
| [Metrics — `03-Metrics`](https://github.com/esolCrusador/NetDecorator.Samples/tree/main/samples/03-Metrics) | `Meter` histogram recorded per call |
| [Tracing + Metrics — `04-TracingAndMetrics`](https://github.com/esolCrusador/NetDecorator.Samples/tree/main/samples/04-TracingAndMetrics) | One decorator combining both; duration taken from `Activity.StartTimeUtc` |

Runnable samples with tests live in the companion repository
[NetDecorator.Samples](https://github.com/esolCrusador/NetDecorator.Samples).

## Generated code transparency

**What you see is what the compiler sees.**

With runtime proxies, the interception pipeline lives behind framework
internals and dynamically generated types. With NetDecorator, the wrapper is an
ordinary `.g.cs` source file compiled alongside the rest of your project:

- **Inspectable** — review exactly how calls are forwarded, awaited, and
  wrapped, with zero hidden runtime plumbing.
- **Compiler-checked** — `csc` compiles the generated C# with the same type,
  nullability, and interface-implementation checks it applies to your own code.
  (Visibility does not make generated code infallible, but mismatches surface
  as normal compiler diagnostics at build time rather than runtime surprises.)
- **Debuggable** — stepping into a decorated call in Visual Studio, Rider, or
  VS Code lands directly in readable generated C# rather than opaque proxy
  frames.

For the `IGreeter` / `Greeter` / `TracingDecorator` example above in namespace
`MyApp`, the generator emits `GreeterDecorated.g.cs`:

```csharp
// <auto-generated/>
#nullable enable
using System;
using System.Threading.Tasks;
using NetDecorator;
using MyApp;
namespace MyApp
{
    public class GreeterDecorated : IGreeter
    {
        private readonly Greeter _decorated;
        private readonly TracingDecorator _decorator;

        public GreeterDecorated(Greeter decorated, TracingDecorator decorator)
        {
            _decorated = decorated ?? throw new global::System.ArgumentNullException(nameof(decorated));
            _decorator = decorator ?? throw new global::System.ArgumentNullException(nameof(decorator));
        }

        public string Greet(string name)
        {
            var executionHandler = _decorator.ExecutionHandler;
            var decoratorState = executionHandler.OnStart(nameof(Greeter), nameof(Greet));
            executionHandler.OnLogArguments?.Invoke(decoratorState, nameof(Greeter), nameof(Greet), new NamedArgument("name", (object?)name));

            try
            {
                var result = _decorated.Greet(name);
                executionHandler.OnResult?.Invoke(decoratorState, nameof(Greeter), nameof(Greet), (object?)result);
                return result!;
            }
            catch (global::System.Exception ex)
            {
                executionHandler.OnException?.Invoke(decoratorState, nameof(Greeter), nameof(Greet), ex, new NamedArgument("name", (object?)name));
                throw;
            }
            finally
            {
                executionHandler.OnStop(decoratorState, nameof(Greeter), nameof(Greet));
            }
        }
    }
}
```

To inspect generated files on disk, enable MSBuild's built-in flag in your
project file (or browse them directly under **Dependencies → Analyzers →
NetDecorator.Generator** in your IDE):

```xml
<PropertyGroup>
  <EmitCompilerGeneratedFiles>true</EmitCompilerGeneratedFiles>
</PropertyGroup>
```

## Production Usage

NetDecorator's underlying generator and runtime design were not written as a
weekend prototype. The implementation has been running in production inside a
real-world modular monolith for approximately two years, powering the
application's internal tracing infrastructure and providing cross-cutting
instrumentation across modules.

This public package (`NetDecorator`) is an extraction of that internal
implementation into a standalone open-source library. While the public NuGet
package itself is newly released, the core pattern, execution-hook model, and
source-generation approach are backed by two years of real production
engineering experience.

## Benchmarks

Measured with [BenchmarkDotNet](https://github.com/dotnet/BenchmarkDotNet)
in [`benchmarks/NetDecorator.Benchmarks`](https://github.com/esolCrusador/NetDecorator/tree/main/benchmarks/NetDecorator.Benchmarks)
on .NET 10 (Intel Core i7-1355U laptop). Values below are medians of three
interleaved runs with 60 s cooldown pauses between cycles to avoid thermal
throttling (individual BenchmarkDotNet reports are included in
[`benchmarks/results`](https://github.com/esolCrusador/NetDecorator/tree/main/benchmarks/results)
for reproducibility). Reproduce them with
`bash benchmarks/run-benchmarks.sync-then-async-x3.sh` (see the benchmarks
README for details); your absolute numbers will vary with hardware. The async
scenario returns an already-completed task (`Task.FromResult`): it measures
wrapper overhead around task-returning calls, not asynchronous I/O.

### Synchronous call

`CalculateTotal(3, 12.5m)` — the method itself allocates nothing, so the
0 B baseline attributes every byte to the scenario under test:

| Method | Mean | Ratio | Allocated |
|---|---:|---:|---:|
| DirectCall (baseline) | 12.01 ns | 1.00 | 0 B |
| NetDecorator_NoOp | 17.68 ns | 1.50 | 0 B |
| ReflectionProxy_NoOp (DispatchProxy) | 45.38 ns | 3.81 | 120 B |
| NetDecorator_Metrics | 61.26 ns | 5.11 | 104 B |
| NetDecorator_Tracing_Disabled | 78.63 ns | 6.53 | 136 B |
| NetDecorator_Logging | 137.01 ns | 11.43 | 544 B |
| NetDecorator_Tracing_Enabled | 229.53 ns | 19.15 | 552 B |

### Asynchronous call

`FormatReceiptAsync(42, "Ada")` returning `Task<string>` — the 120 B
baseline is the completed task plus the receipt string it carries:

| Method | Mean | Ratio | Allocated |
|---|---:|---:|---:|
| DirectCall (baseline) | 31.53 ns | 1.00 | 120 B |
| NetDecorator_NoOp | 37.76 ns | 1.23 | 192 B |
| ReflectionProxy_NoOp (DispatchProxy) | 72.96 ns | 2.33 | 256 B |
| NetDecorator_Metrics | 82.08 ns | 2.70 | 304 B |
| NetDecorator_Tracing_Disabled | 108.16 ns | 3.47 | 328 B |
| NetDecorator_Logging | 151.63 ns | 4.84 | 744 B |
| NetDecorator_Tracing_Enabled | 264.89 ns | 8.74 | 744 B |

### What the numbers prove

- **~6 ns of wrapper overhead and 0 B extra allocation on sync calls.**
  `NetDecorator_NoOp` adds just ~5.7 ns (17.68 ns vs 12.01 ns) and zero
  bytes of heap allocation over `DirectCall` — and is 2.6× faster than the
  `DispatchProxy` reflection proxy (45.38 ns), which boxes its arguments
  and allocates 120 B per call.
- **~6 ns of wrapper overhead on async calls.** On `Task<T>` methods the
  no-op decorator adds only ~6.2 ns and 72 B (192 B vs 120 B) — the
  standard `Task<T>` state-machine box any `async` method needs in order
  to await and run its `finally` hooks. It still beats `DispatchProxy`
  (72.96 ns, 256 B), whose async path must wrap the task to await it.
- **The wrapper is negligible next to the telemetry work itself.** The
  generated wrapper costs ~6 ns; recording a histogram (~61 ns row),
  formatted argument logging (~140–150 ns) and sustaining a live OpenTelemetry
  `Activity` (~230–265 ns) cost an order of magnitude more. You pay for the
  observability you opt into, not for the interception.

> **Engineering guidance: trace I/O boundaries, never tight loops.**
> An enabled `Activity` span adds ~220 ns and ~550 B per call (sync rows:
> 229.53 ns / 552 B vs 12.01 ns / 0 B) — that is `System.Diagnostics.Activity`
> creating, tagging, and disposing the span, which any OpenTelemetry
> pipeline pays. Even with no listener attached, checking for one costs
> ~70 ns and 136 B (`NetDecorator_Tracing_Disabled`). Across an async I/O
> operation that takes milliseconds, ~0.22 µs is completely invisible; in a
> tight synchronous loop run millions of times, it is avoidable CPU and GC
> pressure. Decorate asynchronous service/I/O boundaries (HTTP calls,
> database queries, message handlers) with tracing; for hot inner helpers
> prefer lightweight `Meter` metrics — or don't decorate them at all.

## Supported features and limitations

### Supported

- Synchronous methods (`void` and value/reference return types).
- Asynchronous methods returning `Task`, `Task<T>`, `ValueTask`, and
  `ValueTask<T>` (awaited with `.ConfigureAwait(false)` so `OnResult`,
  `OnException`, and `OnStop` run on actual completion).
- Multiple non-`System` interfaces on a single decorated class (one generated
  wrapper per interface).
- Inherited interface methods (single-level inheritance).
- Types in named namespaces and in the global namespace.
- Strongly typed session state via `ExecutionHandler<TSession>` with cached
  implicit conversion to `ExecutionHandler`.
- Constructor-activated wrappers compatible with any DI container.

### Current limitations

- **Methods only** — interface properties, indexers, and events are not
  generated.
- **Plain parameters only** — `ref`, `out`, and `in` parameter modifiers are
  not currently preserved in generated signatures.
- **Non-generic, public top-level types** — generic interfaces/classes, nested
  types, and generic methods requiring explicit type arguments are not
  currently supported; generated wrappers are always emitted as `public class`.
- **Short attribute form** — the generator matches `[GenerateDecorator(...)]`
  by its short name (not `[GenerateDecoratorAttribute(...)]` or
  namespace-qualified forms).
- **Simple-name wrapper naming** — generated file and type names are derived
  from the interface's simple name (`{Name}Decorated`, stripping a leading
  `I`), so two decorated classes implementing the same interface (or two
  interfaces sharing a simple name) in the same project will collide.
- **Diamond interface hierarchies** — inherited interface methods are not
  deduplicated across multi-level diamond hierarchies.
- **Session state & hook mutability** — value-type `TSession` values box across
  the non-generic `ExecutionHandler` boundary (use a reference type when zero
  allocation matters), and `ExecutionHandler<TSession>` freezes which optional
  hooks are non-null on first conversion to `ExecutionHandler` (initialize the
  handler once and treat it as immutable).

## Requirements and compatibility

- **Target frameworks:** `netstandard2.0`, `net8.0`, `net10.0`, `net11.0`.
- **Compiler / SDK:** Roslyn `4.8.0`+ (.NET 8 SDK / Visual Studio 2022 17.8 or
  newer). Consuming projects need C# 11+ because `ExecutionHandler<TSession>`
  uses `required` properties (`LangVersion` ≥ 11 when targeting older TFMs like
  `netstandard2.0`).
- **Native AOT & trimming:** Supported by the NetDecorator runtime and
  generated code (no reflection or dynamic codegen). Overall AOT/trimming
  compatibility depends on what your decorator hooks call.

## License and contributing

Licensed under Apache-2.0 — see
[LICENSE](https://github.com/esolCrusador/NetDecorator/blob/main/LICENSE).

Bug reports, edge-case reproductions, and pull requests are welcome on
[GitHub](https://github.com/esolCrusador/NetDecorator).

### Author

Boris Sotsky ([esolCrusador](https://github.com/esolCrusador)).
