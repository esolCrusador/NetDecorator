namespace NetDecorator
{
    public readonly record struct NamedArgument(string Name, object? Value);

    public delegate TSession? OnExecutionStart<TSession>(string className, string methodName);
    public delegate void OnLogArguments<TSession>(TSession? instance, string className, string methodName, params NamedArgument[] arguments);
    public delegate void OnExecutionException<TSession>(TSession? instance, string className, string methodName, Exception exception, params NamedArgument[] arguments);
    public delegate void OnExecutionResult<TSession>(TSession? instance, string className, string methodName, object? result);
    public delegate void OnExecitionFinished<TSession>(TSession? instance, string className, string methodName);
    public class ExecutionHandler<TSession>
    {
        private ExecutionHandler? _noneGeneric;

        public required OnExecutionStart<TSession> OnStart { get; set; }
        public OnExecutionException<TSession>? OnException { get; set; }
        public OnExecutionResult<TSession>? OnResult { get; set; }
        public required OnExecitionFinished<TSession> OnStop { get; set; }
        public OnLogArguments<TSession>? OnLogArguments { get; set; }

        public static implicit operator ExecutionHandler(ExecutionHandler<TSession> handler)
            => handler.ToNoneGeneric();

        public ExecutionHandler ToNoneGeneric() => _noneGeneric ??= new ExecutionHandler
        {
            OnStart = (className, methodName) => OnStart(className, methodName),
            OnException = OnException == null ? null : (instance, className, methodName, exception, arguments) => OnException((TSession?)instance, className, methodName, exception, arguments),
            OnResult = OnResult == null ? null : (instance, className, methodName, result) => OnResult((TSession?)instance, className, methodName, result),
            OnStop = (instance, className, methodName) => OnStop((TSession?)instance, className, methodName),
            OnLogArguments = OnLogArguments == null ? null : (instance, className, methodName, arguments) => OnLogArguments((TSession?)instance, className, methodName, arguments)
        };
    }
    public class ExecutionHandler : ExecutionHandler<object>
    {
    }
}
