using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using NetDecorator;

namespace NetDecorator.Benchmarks;

public interface IOrderProcessor
{
    int CalculateTotal(int quantity, decimal unitPrice);
    Task<string> FormatReceiptAsync(int orderId, string customerName);
}

/// <summary>
/// Common base for the benchmark decorators: the generated wrapper's
/// constructor takes this type, so one wrapper shape serves every benchmark
/// with a different concrete decorator plugged in.
/// </summary>
public abstract class BenchmarkDecorator : IDecorator
{
    public abstract ExecutionHandler ExecutionHandler { get; }
}

[GenerateDecorator(typeof(BenchmarkDecorator))]
public class OrderProcessor : IOrderProcessor
{
    public int CalculateTotal(int quantity, decimal unitPrice) => (int)(quantity * unitPrice) + quantity;

    public Task<string> FormatReceiptAsync(int orderId, string customerName) =>
        Task.FromResult($"#{orderId} for {customerName}");
}

public sealed class NoOpDecorator : BenchmarkDecorator
{
    // Initialized once per decorator instance: a real decorator builds its
    // handler once, so reading ExecutionHandler must not allocate the handler (or
    // its forwarding shell) per call.
    public override ExecutionHandler ExecutionHandler { get; } = new()
    {
        OnStart = (_, _) => null,
        OnStop = (_, _, _) => { }
    };
}

public sealed class MetricsDecorator : BenchmarkDecorator
{
    public const string MeterName = "NetDecorator.Benchmarks.Metrics";

    private static readonly Meter Meter = new(MeterName);

    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>(
        "decorator.duration", unit: "ms", description: "Decorated call duration");

    public override ExecutionHandler ExecutionHandler { get; } = new ExecutionHandler<long>
    {
        OnStart = (_, _) => Stopwatch.GetTimestamp(),
        OnStop = (start, className, methodName) =>
        {
            var elapsed = Stopwatch.GetElapsedTime(start);
            Duration.Record(elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("method", $"{className}.{methodName}"));
        }
    };
}

public sealed class TracingDecorator : BenchmarkDecorator
{
    // Activity names are built once per (class, method) pair, like in
    // Wisk's ActivityDecorator: when no listener is attached,
    // StartActivity returns null, but a fresh interpolated name string
    // would still allocate on every call.
    private static readonly ConcurrentDictionary<KeyValuePair<string, string>, string> ActivityNames = new();

    public override ExecutionHandler ExecutionHandler { get; }

    public TracingDecorator(string sourceName)
    {
        var source = new ActivitySource(sourceName);
        ExecutionHandler = new ExecutionHandler<Activity?>
        {
            OnStart = (className, methodName) => source.StartActivity(
                ActivityNames.GetOrAdd(
                    new KeyValuePair<string, string>(className, methodName),
                    static pair => $"{pair.Key}.{pair.Value}")),
            OnException = (activity, _, _, exception, _) =>
            {
                activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
                activity?.AddException(exception);
            },
            OnStop = (activity, _, _) => activity?.Dispose()
        };
    }

}

public sealed class LoggingDecorator : BenchmarkDecorator
{
    public override ExecutionHandler ExecutionHandler { get; }

    public LoggingDecorator(TextWriter writer)
    {
        ExecutionHandler = new ExecutionHandler
        {
            OnStart = (_, _) => null,
            OnLogArguments = (_, _, methodName, arguments) =>
                writer.WriteLine($"[{methodName}] args: {string.Join(", ", arguments.Select(a => $"{a.Name}={a.Value}"))}"),
            OnResult = (_, _, methodName, result) => writer.WriteLine($"[{methodName}] result: {result}"),
            OnStop = (_, _, _) => { }
        };
    }

}

/// <summary>
/// Reflection proxy via <see cref="DispatchProxy"/>: every call goes through
/// <see cref="MethodBase.Invoke(object, object[])"/> with empty start/stop hooks.
/// DispatchProxy has a single synchronous <c>Invoke</c> (no async overload),
/// so async interception is emulated inside it: a <c>Task</c> result is wrapped
/// in an async helper that awaits it and runs the stop hook on completion.
/// </summary>
// Not sealed: DispatchProxy requires the proxy base type to be inheritable.
public class NoOpProxy : DispatchProxy
{
    private static readonly Action OnStartHook = () => { };
    private static readonly Action OnStopHook = () => { };

    private IOrderProcessor _target = null!;

    public static IOrderProcessor Create(IOrderProcessor target)
    {
        var proxy = Create<IOrderProcessor, NoOpProxy>();
        ((NoOpProxy)(object)proxy)._target = target;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        OnStartHook();
        object? result;
        try
        {
            result = targetMethod!.Invoke(_target, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            // Reflection wraps synchronous throws in TargetInvocationException; unwrap
            // (preserving the original stack trace) so callers see the real exception.
            // Faults from asynchronous execution are not
            // seen here — they travel inside the returned Task and surface at the caller's await.
            OnStopHook();
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw; // unreachable — Throw() never returns
        }

        // Async methods: wrap the task so the stop hook runs on completion.
        // (DispatchProxy has a single synchronous Invoke — there is no async
        // overload; completion-aware interception must wrap the task.)
        if (result is Task task)
            return targetMethod!.ReturnType.IsGenericType
                ? WrapAsync(task, targetMethod.ReturnType)
                : WrapNonGenericAsync(task);

        OnStopHook();
        return result;
    }

    private static readonly ConcurrentDictionary<Type, Func<Task, Task>> AsyncWrappers = new();

    private static Task WrapAsync(Task task, Type returnType)
        => AsyncWrappers.GetOrAdd(returnType, static tt =>
            (Func<Task, Task>)typeof(NoOpProxy)
                .GetMethod(nameof(WrapAsyncGeneric), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(tt.GetGenericArguments()[0])
                .CreateDelegate(typeof(Func<Task, Task>)))(task);

    private static Task WrapAsyncGeneric<T>(Task task) => WrapAsyncCore((Task<T>)task);

    private static async Task<T> WrapAsyncCore<T>(Task<T> task)
    {
        try
        {
            return await task.ConfigureAwait(false);
        }
        finally
        {
            OnStopHook();
        }
    }

    private static async Task WrapNonGenericAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        finally
        {
            OnStopHook();
        }
    }
}

/// <summary>
/// Shared per-process setup for both benchmark classes: every scenario
/// wrapper plus the MeterListener/ActivityListener wiring, created once
/// in [GlobalSetup] and disposed in [GlobalCleanup].
/// </summary>
internal sealed class BenchmarkSetup : IDisposable
{
    private const string DisabledTraceSource = "NetDecorator.Benchmarks.Tracing.Disabled";
    private const string EnabledTraceSource = "NetDecorator.Benchmarks.Tracing.Enabled";

    private readonly MeterListener _meterListener;
    private readonly ActivityListener _activityListener;

    private BenchmarkSetup(
        IOrderProcessor direct,
        IOrderProcessor proxy,
        IOrderProcessor noOp,
        IOrderProcessor metrics,
        IOrderProcessor logging,
        IOrderProcessor tracingDisabled,
        IOrderProcessor tracingEnabled,
        MeterListener meterListener,
        ActivityListener activityListener)
    {
        Direct = direct;
        Proxy = proxy;
        NoOp = noOp;
        Metrics = metrics;
        Logging = logging;
        TracingDisabled = tracingDisabled;
        TracingEnabled = tracingEnabled;
        _meterListener = meterListener;
        _activityListener = activityListener;
    }

    public IOrderProcessor Direct { get; }
    public IOrderProcessor Proxy { get; }
    public IOrderProcessor NoOp { get; }
    public IOrderProcessor Metrics { get; }
    public IOrderProcessor Logging { get; }
    public IOrderProcessor TracingDisabled { get; }
    public IOrderProcessor TracingEnabled { get; }

    public static BenchmarkSetup Create()
    {
        // Listener first, so the metrics instrument is observed from the start.
        var meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == MetricsDecorator.MeterName)
                    listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<double>((_, _, _, _) => { });
        meterListener.Start();

        var impl = new OrderProcessor();
        var proxy = NoOpProxy.Create(impl);
        var noOp = new OrderProcessorDecorated(impl, new NoOpDecorator());
        var metrics = new OrderProcessorDecorated(impl, new MetricsDecorator());
        var logging = new OrderProcessorDecorated(impl, new LoggingDecorator(TextWriter.Null));
        var tracingDisabled = new OrderProcessorDecorated(new OrderProcessor(), new TracingDecorator(DisabledTraceSource));
        var tracingEnabled = new OrderProcessorDecorated(new OrderProcessor(), new TracingDecorator(EnabledTraceSource));

        // The listener subscribes only to the Enabled source, so the
        // Disabled decorator's StartActivity takes the listener-free fast
        // path. One ActivitySource per tracing variant is what tells the
        // two apart reliably — in child processes, in-process runs, and
        // IDE runners alike.
        var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == EnabledTraceSource,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(activityListener);

        return new BenchmarkSetup(impl, proxy, noOp, metrics, logging, tracingDisabled, tracingEnabled, meterListener, activityListener);
    }

    public void Dispose()
    {
        _meterListener.Dispose();
        _activityListener.Dispose();
    }
}

/// <summary>
/// One synchronous call per benchmark: <c>CalculateTotal</c> allocates
/// nothing itself, so every byte in the Allocated column belongs to the
/// scenario under test (proxy argument boxing, metrics tags, tracing...).
/// </summary>
[MemoryDiagnoser]
[RankColumn]
public class SyncDecoratorBenchmarks
{
    private BenchmarkSetup _setup = null!;

    [GlobalSetup]
    public void GlobalSetup() => _setup = BenchmarkSetup.Create();

    [GlobalCleanup]
    public void GlobalCleanup() => _setup.Dispose();

    [Benchmark(Baseline = true)]
    public int DirectCall() => _setup.Direct.CalculateTotal(3, 12.5m);

    [Benchmark]
    public int ReflectionProxy_NoOp() => _setup.Proxy.CalculateTotal(3, 12.5m);

    [Benchmark]
    public int NetDecorator_NoOp() => _setup.NoOp.CalculateTotal(3, 12.5m);

    [Benchmark]
    public int NetDecorator_Metrics() => _setup.Metrics.CalculateTotal(3, 12.5m);

    [Benchmark]
    public int NetDecorator_Logging() => _setup.Logging.CalculateTotal(3, 12.5m);

    [Benchmark]
    public int NetDecorator_Tracing_Disabled() => _setup.TracingDisabled.CalculateTotal(3, 12.5m);

    [Benchmark]
    public int NetDecorator_Tracing_Enabled() => _setup.TracingEnabled.CalculateTotal(3, 12.5m);
}

/// <summary>
/// One asynchronous call per benchmark via BenchmarkDotNet's native
/// Task&lt;T&gt; support: the returned task is synchronously completed
/// (Task.FromResult inside the processor), so this measures the async
/// wrapping path itself with no .Result-style blocking anywhere.
/// </summary>
[MemoryDiagnoser]
[RankColumn]
public class AsyncDecoratorBenchmarks
{
    private BenchmarkSetup _setup = null!;

    [GlobalSetup]
    public void GlobalSetup() => _setup = BenchmarkSetup.Create();

    [GlobalCleanup]
    public void GlobalCleanup() => _setup.Dispose();

    [Benchmark(Baseline = true)]
    public Task<string> DirectCall() => _setup.Direct.FormatReceiptAsync(42, "Ada");

    [Benchmark]
    public Task<string> ReflectionProxy_NoOp() => _setup.Proxy.FormatReceiptAsync(42, "Ada");

    [Benchmark]
    public Task<string> NetDecorator_NoOp() => _setup.NoOp.FormatReceiptAsync(42, "Ada");

    [Benchmark]
    public Task<string> NetDecorator_Metrics() => _setup.Metrics.FormatReceiptAsync(42, "Ada");

    [Benchmark]
    public Task<string> NetDecorator_Logging() => _setup.Logging.FormatReceiptAsync(42, "Ada");

    [Benchmark]
    public Task<string> NetDecorator_Tracing_Disabled() => _setup.TracingDisabled.FormatReceiptAsync(42, "Ada");

    [Benchmark]
    public Task<string> NetDecorator_Tracing_Enabled() => _setup.TracingEnabled.FormatReceiptAsync(42, "Ada");
}
