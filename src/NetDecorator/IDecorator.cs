namespace NetDecorator
{
    public interface IDecorator
    {
        /// <summary>
        /// The handler reused for every decorated call. Implementations must
        /// initialize it once (auto-property initializer or constructor) and
        /// return the same cached instance — never allocate a fresh handler
        /// per call.
        /// </summary>
        public ExecutionHandler ExecutionHandler { get; }
    }
}
