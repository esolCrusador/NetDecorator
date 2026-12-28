# NetDecorator

Source-generated decorators driven by execution hooks.

Mark a class with `[GenerateDecorator(typeof(MyDecorator))]` and the included
source generator emits an `XxxDecorated` wrapper for every interface of that
class. Each generated method runs your decorator's hooks around the real call:

- `OnStart(className, methodName)` — runs before the call, returns session state
- `OnLogArguments(state, arguments)` — optional; runs after `OnStart` (see below)
- `OnResult(state, result)` — optional; runs after a successful call
- `OnException(state, exception, arguments)` — optional; runs when the call throws
- `OnStop(state)` — always runs last (`finally`)

Your decorator implements the single-method `IDecorator` interface and returns
an `ExecutionHandler` per execution:

```csharp
using NetDecorator;

public class TracingDecorator : IDecorator
{
    private static readonly ActivitySource Source = new("MyApp");

    public ExecutionHandler OnExecution() => new()
    {
        OnStart = (className, methodName) => Source.StartActivity(methodName),
        OnException = (state, exception, arguments) =>
            (state as Activity)?.SetStatus(ActivityStatusCode.Error),
        OnStop = state => (state as Activity)?.Dispose()
    };
}
```

## Argument logging without the allocation

`OnLogArguments` is optional. Generated code invokes it through a
null-conditional call right after `OnStart`:

```csharp
executionHandler.OnLogArguments?.Invoke(decoratorState, new NamedArgument("name", (object?)name));
```

When no logger is registered the delegate is null and the `NamedArgument`
objects are never created — argument logging costs nothing on the hot path.
Register it only in environments that need call-argument traces:

```csharp
OnLogArguments = (state, arguments) =>
    Console.WriteLine(string.Join(", ", arguments.Select(a => $"{a.Name}={a.Value}")))
```

The same applies to the other optional hooks: `OnResult` and `OnException` are
invoked conditionally, so an unset handler never triggers `result.ToString()` or
the exception-path argument list. On the exception path the named arguments are
built only inside `catch`, as exceptions are the rare path.

## Use cases

Because every concern is just a set of hooks, one decorator can combine
use cases, and different decorated classes can use different decorators:

| Use case | Sample | Shows |
|---|---|---|
| Tracing | [01-Tracing](https://github.com/esolCrusador/NetDecorator.Samples/tree/main/samples/01-Tracing) | `ActivitySource` activity per call |
| Logging | [02-Logging](https://github.com/esolCrusador/NetDecorator.Samples/tree/main/samples/02-Logging) | Arguments, result, and exception logging |
| Metrics | [03-Metrics](https://github.com/esolCrusador/NetDecorator.Samples/tree/main/samples/03-Metrics) | `Meter` histogram recorded per call |
| Tracing + Metrics | [04-TracingAndMetrics](https://github.com/esolCrusador/NetDecorator.Samples/tree/main/samples/04-TracingAndMetrics) | One decorator combining both; duration taken from `Activity.StartTimeUtc` |

Runnable samples with tests live in the companion repository
[**NetDecorator.Samples**](https://github.com/esolCrusador/NetDecorator.Samples).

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
of the interface:

```csharp
services.AddSingleton<TracingDecorator>();
services.AddScoped<Greeter>();
services.AddScoped<IGreeter>(sp => new GreeterDecorated(
    sp.GetRequiredService<Greeter>(),
    sp.GetRequiredService<TracingDecorator>()));
```

## How it works

The package ships two things in one NuGet package:

- the runtime types (`IDecorator`, `ExecutionHandler`, `GenerateDecoratorAttribute`)
  for `netstandard2.0`, `net8.0`, `net10.0`, and `net11.0`;
- a Roslyn source generator (`analyzers/dotnet/cs`) that emits the
  `XxxDecorated` wrappers at compile time.

Reference the package as usual — no extra analyzer wiring needed:

```xml
<PackageReference Include="NetDecorator" Version="1.0.3" />
```

## License

Apache-2.0 — see [LICENSE](LICENSE).

## Author

Boris Sotsky ([esolCrusador](https://github.com/esolCrusador)).
