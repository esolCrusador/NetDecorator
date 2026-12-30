# Agent guidance

## Decorating with NetDecorator

- Apply `[GenerateDecorator(typeof(...))]` to service/I/O boundary types
  (HTTP/service entry points, database accessors, message handlers) — one
  wrapper per boundary call, never per item.
- Never decorate per-item/per-iteration helpers in tight loops. Measured
  on .NET 10 (i7-1355U, see README → Benchmarks): the no-op wrapper costs
  ~5–6 ns and 0 B (sync), but an enabled `Activity` span costs ~220 ns and
  ~550 B per call, and even `StartActivity` with no listener attached costs
  ~66 ns / 136 B. Across millisecond async I/O that is invisible; in a hot
  loop it is pure CPU/GC pressure. In hot paths use `Meter` metrics or skip
  decoration entirely.
- Initialize the handler once: `public ExecutionHandler ExecutionHandler { get; }`
  via an auto-property initializer or a constructor assignment. Never use
  a computed `=> new() { ... }` property body — conversion to the
  non-generic handler is implicit, but it builds/caches its forwarding
  shell per instance, so a fresh handler per call still allocates per call.
- Register both the concrete service and the generated `%ServiceName%Decorated`
  wrapper in DI (`services.AddSingleton<MyDecorator>();`
  `services.AddSingleton<MyService>();`
  `services.AddSingleton<IMyService, MyServiceDecorated>();`) — the wrapper
  is constructor-activated with the concrete service and the decorator.
- Prefer `AddSingleton` for stateless services and decorators to avoid
  per-request wrapper allocations; use `AddScoped` (or `AddTransient`)
  when the decorated service depends on scoped resources — never capture a
  scoped dependency inside a singleton wrapper.
- Leave optional hooks (`OnResult`, `OnException`, `OnLogArguments`) null
  unless you need them: generated code null-checks them, so unset hooks are
  free and skip all argument/name allocations.
- Session types that cross the non-generic boundary (e.g. `long`
  timestamps) box per call; keep sessions reference types where the
  zero-allocation happy path matters.
