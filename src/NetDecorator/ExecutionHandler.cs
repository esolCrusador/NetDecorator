namespace NetDecorator
{
    public readonly record struct NamedArgument(string Name, object? Value);

    public delegate TSession? OnExecutionStart<TSession>(string className, string methodName);
    public delegate void OnLogArguments<TSession>(TSession? instance, params NamedArgument[] arguments);
    public delegate void OnExecutionException<TSession>(TSession? instance, Exception exception, params NamedArgument[] arguments);
    public delegate void OnExecutionResult<TSession>(TSession? instance, string? result);
    public delegate void OnExecitionFinished<TSession>(TSession? instance);
    public class ExecutionHandler<TSession>
    {
        private ExecutionHandler? _noneGeneric;

        public required OnExecutionStart<TSession> OnStart { get; set; }
        public required OnExecutionException<TSession> OnException { get; set; }
        public required OnExecutionResult<TSession> OnResult { get; set; }
        public required OnExecitionFinished<TSession> OnStop { get; set; }
        public OnLogArguments<TSession>? OnLogArguments { get; set; }

        public ExecutionHandler ToNoneGeneric() => _noneGeneric ??= new ExecutionHandler
        {
            OnStart = (className, methodName) => OnStart(className, methodName),
            OnException = (instance, exception, arguments) => OnException((TSession?)instance, exception, arguments),
            OnResult = (instance, result) => OnResult((TSession?)instance, result),
            OnStop = (instance) => OnStop((TSession?)instance),
            OnLogArguments = OnLogArguments == null ? null : (instance, arguments) => OnLogArguments((TSession?)instance, arguments)
        };
    }
    public class ExecutionHandler : ExecutionHandler<object>
    {
    }
}
