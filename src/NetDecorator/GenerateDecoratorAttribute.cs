namespace NetDecorator
{
    /// <summary>
    /// Marks a class for <c>{ServiceName}Decorated</c> wrapper generation
    /// (e.g., <c>GreeterDecorated</c> for <c>IGreeter</c>) driven by the
    /// <paramref name="decorator"/> type's <see cref="IDecorator.ExecutionHandler"/> handler.
    /// </summary>
    /// <remarks>
    /// Decorate service boundaries (public APIs, I/O entry points, message
    /// handlers), not hot inner helpers. The generated wrapper itself costs
    /// ~5-6 ns and zero allocation with no telemetry, but an enabled
    /// <c>Activity</c> span costs ~220 ns and ~550 B per call (and ~66 ns /
    /// 136 B even with no listener attached) — inside a tight loop that is
    /// pure CPU and GC pressure. In loops, prefer Meter metrics or no
    /// decoration at all. See the Benchmarks section of the README.
    /// </remarks>
    [AttributeUsage(AttributeTargets.Class)]
    public class GenerateDecoratorAttribute : Attribute
    {
        public GenerateDecoratorAttribute(Type decorator)
        {
        }
    }
}
