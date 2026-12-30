# NetDecorator

Zero-reflection, Roslyn-generated method decorators for .NET. Wrap your
services with lifecycle hooks for OpenTelemetry tracing, logging, and
metrics — compiled directly into plain C# wrapper classes at build time.

- **Zero runtime reflection** — a Roslyn source generator emits strongly
  typed `%ServiceName%Decorated` wrappers at compile time: no proxies, no IL emit,
  no startup penalty.
- **Native AOT & trimming friendly** — the runtime types and the generated
  code use no reflection, so they compose with Native AOT and aggressive
  trimming (your decorator's own code permitting).
- **Zero happy-path argument allocations** — optional hooks are invoked
  through null-conditional calls (`?.Invoke`), so `NamedArgument`
  construction, boxing, and the `params` array are skipped entirely unless
  a hook is registered (see below).

Mark a class with `[GenerateDecorator(typeof(MyDecorator))]` and the
generator emits an `%ServiceName%Decorated` wrapper for every non-`System` interface
of that class. Each generated method runs your decorator's hooks around the
real call:

- `OnStart(className, methodName)` — runs before the call, returns session state
- `OnLogArguments(state, className, methodName, arguments)` — optional; runs after `OnStart` (see below)
- `OnResult(state, className, methodName, result)` — optional; runs after a successful call
- `OnException(state, className, methodName, exception, arguments)` — optional; runs when the call throws
- `OnStop(state, className, methodName)` — always runs last (`finally`)

Your decorator implements the single-property `IDecorator` interface and exposes
its cached `ExecutionHandler` through the `ExecutionHandler` get-only property (initialized
once, reused on every call):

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

## Argument logging without the allocation

`OnLogArguments` is optional. Generated code invokes it through a
null-conditional call right after `OnStart`:

```csharp
executionHandler.OnLogArguments?.Invoke(decoratorState, nameof(Greeter), nameof(Greet), new NamedArgument("name", (object?)name));
```

When no logger is registered the delegate is null and the `NamedArgument`
objects are never created — argument logging costs nothing on the hot path.
Register it only in environments that need call-argument traces:

```csharp
OnLogArguments = (state, className, methodName, arguments) =>
    Console.WriteLine(string.Join(", ", arguments.Select(a => $"{a.Name}={a.Value}")))
```

The same applies to the other optional hooks: `OnResult` and `OnException` are
invoked conditionally, so an unset handler never triggers `result.ToString()` or
the exception-path argument list. On the exception path the named arguments are
built only inside `catch`, as exceptions are the rare path.

## What gets generated

The wrapper is plain, readable C# — stepping into a decorated call in the
debugger lands in code that looks hand-written (excerpt for one method;
usings and `#nullable` directives omitted):

```csharp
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
            executionHandler.OnResult?.Invoke(decoratorState, nameof(Greeter), nameof(Greet), result?.ToString());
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
```

Calling a decorated method costs the same as calling a hand-written
wrapper that invokes the same hooks — there is no proxy or reflection in
the call path.

## Use cases

Because every concern is just a set of hooks, one decorator can combine
use cases, and different decorated classes can use different decorators:

| Sample | Shows |
|---|---|
| [Tracing — `01-Tracing`](https://github.com/esolCrusador/NetDecorator.Samples/tree/main/samples/01-Tracing) | `ActivitySource` activity per call; exceptions tag the activity as error |
| [Logging — `02-Logging`](https://github.com/esolCrusador/NetDecorator.Samples/tree/main/samples/02-Logging) | Arguments, result, and exception logging |
| [Metrics — `03-Metrics`](https://github.com/esolCrusador/NetDecorator.Samples/tree/main/samples/03-Metrics) | `Meter` histogram recorded per call |
| [Tracing + Metrics — `04-TracingAndMetrics`](https://github.com/esolCrusador/NetDecorator.Samples/tree/main/samples/04-TracingAndMetrics) | One decorator combining both; duration taken from `Activity.StartTimeUtc` |

Runnable samples with tests live in the companion repository
[NetDecorator.Samples](https://github.com/esolCrusador/NetDecorator.Samples).

## Quick start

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

// Use the generated wrapper anywhere the interface is consumed:
IGreeter greeter = new GreeterDecorated(new Greeter(), new TracingDecorator());
var greeting = greeter.Greet("World"); // traced via ActivitySource
```

With Microsoft.Extensions.DependencyInjection, register the wrapper in place
of the interface and let the container activate it through its constructor.
For stateless services, prefer `AddSingleton` to avoid per-request
allocations (`AddScoped` and `AddTransient` are also supported when your
dependencies require them):

```csharp
services.AddSingleton<TracingDecorator>();
services.AddSingleton<Greeter>();
services.AddSingleton<IGreeter, GreeterDecorated>();
```

If the decorated service depends on scoped resources, register that chain
as scoped instead — never capture a scoped dependency inside a singleton
wrapper.

## How it works

The package ships two things in one NuGet package:

- the runtime types (`IDecorator`, `ExecutionHandler`, `GenerateDecoratorAttribute`)
  for `netstandard2.0`, `net8.0`, `net10.0`, and `net11.0`;
- a Roslyn source generator (`analyzers/dotnet/cs`) that emits the
  `%ServiceName%Decorated` wrappers at compile time.

Reference the package as usual — no extra analyzer wiring needed:

```xml
<PackageReference Include="NetDecorator" Version="1.2.1" />
```

## Benchmarks

Measured with [BenchmarkDotNet](https://github.com/dotnet/BenchmarkDotNet)
in [`benchmarks/NetDecorator.Benchmarks`](https://github.com/esolCrusador/NetDecorator/tree/main/benchmarks/NetDecorator.Benchmarks)
on .NET 10 (Intel Core i7-1355U laptop): three interleaved sync/async runs
with 60 s cooldown pauses between cycles to avoid thermal throttling. The
values below are the medians of the three runs, which converged within
~1–2 ns per row — a single run may still differ by a few ns. Reproduce them
with `bash benchmarks/run-benchmarks.sync-then-async-x3.sh` (see the
benchmarks README for details); your absolute numbers will vary with
hardware. The async scenario returns an already-completed task
(`Task.FromResult`): it measures wrapper overhead around task-returning
calls, not asynchronous I/O.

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

## License

Apache-2.0 — see [LICENSE](https://github.com/esolCrusador/NetDecorator/blob/main/LICENSE).

## Author

Boris Sotsky ([esolCrusador](https://github.com/esolCrusador)).
