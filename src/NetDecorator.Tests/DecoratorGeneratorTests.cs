using System.Collections.Immutable;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.CodeAnalysis.CSharp;
using NetDecorator;
using NetDecorator.Generator;
using Xunit;

namespace NetDecorator.Tests
{
    public interface IGreeter
    {
        string Greet(string name);
        Task<string> GreetAsync(string name);
        void Boom(string reason);
        Task DoWorkAsync(string name);
        ValueTask<string> GreetValueAsync(string name);
        ValueTask PingValueAsync(string name);
        void Ping();
        ResultProbe GetResult();
    }

    [GenerateDecorator(typeof(RecordingDecorator))]
    public class Greeter : IGreeter
    {
        public string Greet(string name) =>
            name == "boom" ? throw new InvalidOperationException("boom") : $"Hello {name}";

        public async Task<string> GreetAsync(string name)
        {
            await Task.Yield();
            return $"Hello {name}";
        }

        public void Boom(string reason) => throw new ArgumentException(reason, nameof(reason));

        public async Task DoWorkAsync(string name)
        {
            await Task.Yield();
        }

        public async ValueTask<string> GreetValueAsync(string name)
        {
            await Task.Yield();
            return name == "boom" ? throw new InvalidOperationException("boom") : $"Hello {name}";
        }

        public async ValueTask PingValueAsync(string name)
        {
            await Task.Yield();
        }

        public void Ping()
        {
        }

        public ResultProbe GetResult() => ResultProbe.Instance;
    }

    /// <summary>
    /// Result whose <see cref="object.ToString"/> throws: generated code must hand the
    /// result object itself to OnResult, never its string representation.
    /// </summary>
    public sealed class ResultProbe
    {
        public static readonly ResultProbe Instance = new();

        public override string ToString() =>
            throw new InvalidOperationException("Generated code must pass the result object through, not its string representation.");
    }

    /// <summary>Records every hook invocation. The method name is carried as session state.</summary>
    public class RecordingDecorator : IDecorator
    {
        public RecordingDecorator(bool logArguments = true, bool includeResultAndExceptionHandlers = true)
        {
            ExecutionHandler = BuildHandler(logArguments, includeResultAndExceptionHandlers);
        }

        public ExecutionHandler ExecutionHandler { get; }

        public List<string> Events { get; } = new();

        public List<NamedArgument[]> ArgumentLogs { get; } = new();

        public List<NamedArgument[]> ExceptionArgumentLogs { get; } = new();

        public List<object?> Results { get; } = new();

        private ExecutionHandler BuildHandler(bool logArguments, bool includeResultAndExceptionHandlers) => new()
        {
            OnStart = (className, methodName) =>
            {
                Events.Add($"start:{className}.{methodName}");
                return methodName;
            },
            OnLogArguments = logArguments
                ? (state, className, methodName, arguments) =>
                {
                    ArgumentLogs.Add(arguments);
                    Events.Add($"args:{state}");
                }
                : null,
            OnResult = includeResultAndExceptionHandlers
                ? (state, className, methodName, result) =>
                {
                    Results.Add(result);
                    // Format strings inline; never call ToString() on results here, so a
                    // probe result whose ToString() throws still reaches the assertion.
                    Events.Add($"result:{state}={result as string ?? "<object>"}");
                }
                : null,
            OnException = includeResultAndExceptionHandlers
                ? (state, className, methodName, exception, arguments) =>
                {
                    Events.Add($"ex:{state}:{exception.Message}");
                    ExceptionArgumentLogs.Add(arguments);
                }
                : null,
            OnStop = (state, className, methodName) => Events.Add($"stop:{state}")
        };
    }

    [Trait("Category", "Fast")]
    public class DecoratorGeneratorTests : IDisposable
    {
        private readonly RecordingDecorator _decorator = new();
        private readonly ServiceProvider _serviceProvider;

        // Common provider for all tests: the container builds GreeterDecorated
        // via constructor activation, exactly as in the README quick start.
        // xUnit creates a fresh test-class instance per test, so the provider
        // (and the decorator's recorded events) start clean for every test.
        public DecoratorGeneratorTests() => _serviceProvider = CreateProvider(_decorator);

        private IGreeter CreateDecorated() => _serviceProvider.GetRequiredService<IGreeter>();

        // Variant tests (no argument logging / no optional handlers) need
        // their own decorator configuration, hence their own provider.
        private static ServiceProvider CreateProvider(RecordingDecorator decorator)
        {
            var services = new ServiceCollection();
            services.AddSingleton(decorator);
            services.AddScoped<Greeter>();
            services.AddScoped<IGreeter, GreeterDecorated>();
            return services.BuildServiceProvider();
        }

        public void Dispose() => _serviceProvider.Dispose();

        [Fact]
        public void SyncCall_DelegatesLogsArgumentsAndResult()
        {
            var decorated = CreateDecorated();

            var result = decorated.Greet("World");

            result.Should().Be("Hello World");
            _decorator.Events.Should().ContainInOrder("start:Greeter.Greet", "args:Greet", "result:Greet=Hello World", "stop:Greet");
            _decorator.ArgumentLogs.Should().ContainSingle()
                .Which.Should().ContainSingle().Which.Should().Be(new NamedArgument("name", "World"));
            _decorator.ExceptionArgumentLogs.Should().BeEmpty();
        }

        [Fact]
        public void SyncCall_OnResultReceivesResultObjectItself()
        {
            var decorated = CreateDecorated();

            var result = decorated.GetResult();

            result.Should().BeSameAs(ResultProbe.Instance);
            _decorator.Results.Should().ContainSingle().Which.Should().BeSameAs(ResultProbe.Instance);
        }

        [Fact]
        public async Task AsyncCall_DelegatesLogsArgumentsAndResult()
        {
            var decorated = CreateDecorated();

            var result = await decorated.GreetAsync("World");

            result.Should().Be("Hello World");
            _decorator.Events.Should().ContainInOrder("start:Greeter.GreetAsync", "args:GreetAsync", "result:GreetAsync=Hello World", "stop:GreetAsync");
        }

        [Fact]
        public async Task AsyncShapes_TaskValueTaskAndValueTaskOfResult()
        {
            var decorated = CreateDecorated();

            await decorated.DoWorkAsync("World");
            (await decorated.GreetValueAsync("World")).Should().Be("Hello World");
            await decorated.PingValueAsync("World");

            var act = async () => await decorated.GreetValueAsync("boom");
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");

            _decorator.Events.Should().ContainInOrder(
                "start:Greeter.DoWorkAsync", "args:DoWorkAsync", "stop:DoWorkAsync",
                "start:Greeter.GreetValueAsync", "args:GreetValueAsync", "result:GreetValueAsync=Hello World", "stop:GreetValueAsync",
                "start:Greeter.PingValueAsync", "args:PingValueAsync", "stop:PingValueAsync",
                "start:Greeter.GreetValueAsync", "args:GreetValueAsync", "ex:GreetValueAsync:boom", "stop:GreetValueAsync");
            _decorator.ExceptionArgumentLogs.Should().ContainSingle()
                .Which.Should().ContainSingle().Which.Should().Be(new NamedArgument("name", "boom"));
        }

        [Fact]
        public void Exception_ForwardsAndLogsArguments()
        {
            var decorated = CreateDecorated();

            var act = () => decorated.Greet("boom");

            act.Should().Throw<InvalidOperationException>().WithMessage("boom");
            _decorator.Events.Should().ContainInOrder("start:Greeter.Greet", "args:Greet", "ex:Greet:boom", "stop:Greet");
            _decorator.ExceptionArgumentLogs.Should().ContainSingle()
                .Which.Should().ContainSingle().Which.Should().Be(new NamedArgument("name", "boom"));
        }

        [Fact]
        public void NullOnLogArguments_StillWorksAndNeverLogsArguments()
        {
            using var provider = CreateProvider(new RecordingDecorator(logArguments: false));
            var decorator = provider.GetRequiredService<RecordingDecorator>();
            var decorated = provider.GetRequiredService<IGreeter>();

            var result = decorated.Greet("World");

            result.Should().Be("Hello World");
            decorator.Events.Should().ContainInOrder("start:Greeter.Greet", "result:Greet=Hello World", "stop:Greet");
            decorator.ArgumentLogs.Should().BeEmpty();
        }

        [Fact]
        public void ParameterlessVoidCall_EmitsNoArgumentLog()
        {
            var decorated = CreateDecorated();

            decorated.Ping();

            _decorator.Events.Should().ContainInOrder("start:Greeter.Ping", "stop:Ping");
            _decorator.ArgumentLogs.Should().BeEmpty();
        }

        [Fact]
        public async Task OptionalHandlers_Omitted_StillDelegatesAndRethrows()
        {
            using var provider = CreateProvider(
                new RecordingDecorator(logArguments: false, includeResultAndExceptionHandlers: false));
            var decorator = provider.GetRequiredService<RecordingDecorator>();
            var decorated = provider.GetRequiredService<IGreeter>();

            decorated.Greet("World").Should().Be("Hello World");
            (await decorated.GreetAsync("World")).Should().Be("Hello World");
            var act = () => decorated.Greet("boom");
            act.Should().Throw<InvalidOperationException>().WithMessage("boom");

            decorator.Events.Should().ContainInOrder(
                "start:Greeter.Greet", "stop:Greet",
                "start:Greeter.GreetAsync", "stop:GreetAsync",
                "start:Greeter.Greet", "stop:Greet");
        }

        [Fact]
        public void ToNoneGeneric_NullOptionalHandlers_StayNull()
        {
            var handler = new ExecutionHandler<string>
            {
                OnStart = (className, methodName) => methodName,
                OnStop = (state, className, methodName) => { }
            };

            var noneGeneric = handler.ToNoneGeneric();

            noneGeneric.OnResult.Should().BeNull();
            noneGeneric.OnException.Should().BeNull();
            noneGeneric.OnLogArguments.Should().BeNull();
        }

        [Fact]
        public void ToNoneGeneric_MapsAllDelegates()
        {
            var events = new List<string>();
            var handler = new ExecutionHandler<string>
            {
                OnStart = (className, methodName) => { events.Add($"start:{methodName}"); return "session"; },
                OnLogArguments = (state, className, methodName, arguments) => events.Add($"args:{state}:{arguments.Length}"),
                OnResult = (state, className, methodName, result) => events.Add($"result:{state}={result}"),
                OnException = (state, className, methodName, exception, arguments) => events.Add($"ex:{state}:{exception.Message}:{arguments.Length}"),
                OnStop = (state, className, methodName) => events.Add($"stop:{state}")
            };

            var noneGeneric = handler.ToNoneGeneric();
            var state = noneGeneric.OnStart("Greeter", "Greet");
            noneGeneric.OnLogArguments!(state, "Greeter", "Greet", new NamedArgument("name", "World"));
            noneGeneric.OnResult!(state, "Greeter", "Greet", "Hello World");
            noneGeneric.OnException!(state, "Greeter", "Greet", new InvalidOperationException("boom"), new NamedArgument("name", "boom"));
            noneGeneric.OnStop(state, "Greeter", "Greet");

            events.Should().ContainInOrder("start:Greet", "args:session:1", "result:session=Hello World", "ex:session:boom:1", "stop:session");
            noneGeneric.Should().BeSameAs(handler.ToNoneGeneric());
        }

        [Fact]
        public void NullConditional_OnLogArguments_DoesNotEvaluateArgumentsWhenNull()
        {
            var evaluations = 0;
            object? Probe()
            {
                evaluations++;
                return "x";
            }

            var handler = new ExecutionHandler
            {
                OnStart = (className, methodName) => null,
                OnStop = (state, className, methodName) => { }
            };

            // OnLogArguments is null: the argument list must not be evaluated at all —
            // no NamedArgument construction, no params array, no boxing.
            handler.OnLogArguments?.Invoke(null, "Greeter", "Greet", new NamedArgument("name", Probe()));
            evaluations.Should().Be(0);

            handler.OnLogArguments = (state, className, methodName, arguments) => { };
            handler.OnLogArguments?.Invoke(null, "Greeter", "Greet", new NamedArgument("name", Probe()));
            evaluations.Should().Be(1);
        }

        [Fact]
        public void Driver_GeneratedSource_UsesNetDecoratorAndConditionalArgumentLogging()
        {
            var source = """
                using System;
                using System.Threading.Tasks;
                using NetDecorator;

                public interface IGreeter
                {
                    string Greet(string name);
                    Task<string> GreetAsync(string name);
                    Task DoWorkAsync(string name);
                    ValueTask<string> GreetValueAsync(string name);
                    ValueTask PingValueAsync(string name);
                    void Ping();
                }

                public class MyDecorator : IDecorator
                {
                    public ExecutionHandler ExecutionHandler { get; } = new ExecutionHandler
                    {
                        OnStart = (className, methodName) => methodName,
                        OnResult = (state, className, methodName, result) => { },
                        OnException = (state, className, methodName, exception, arguments) => { },
                        OnStop = (state, className, methodName) => { }
                    };
                }

                [GenerateDecorator(typeof(MyDecorator))]
                public class Greeter : IGreeter
                {
                    public string Greet(string name) => name;
                    public Task<string> GreetAsync(string name) => Task.FromResult(name);
                    public Task DoWorkAsync(string name) => Task.CompletedTask;
                    public ValueTask<string> GreetValueAsync(string name) => new ValueTask<string>(name);
                    public ValueTask PingValueAsync(string name) => default;
                    public void Ping() { }
                }
                """;

            var (generated, compilationErrors) = RunGenerator(source);

            compilationErrors.Should().BeEmpty();
            generated.Should().ContainSingle();
            var generatedText = generated[0];
            generatedText.Should().Contain("using NetDecorator;");
            generatedText.Should().Contain("public class GreeterDecorated : IGreeter");
            generatedText.Should().Contain("executionHandler.OnLogArguments?.Invoke(decoratorState, nameof(Greeter), nameof(Greet), new NamedArgument(\"name\", (object?)name));");
            generatedText.Should().Contain("executionHandler.OnResult?.Invoke(decoratorState, nameof(Greeter), nameof(Greet), (object?)result)");
            generatedText.Should().Contain("executionHandler.OnException?.Invoke(decoratorState, nameof(Greeter), nameof(Greet), ex, new NamedArgument(\"name\", (object?)name))");
            generatedText.Should().Contain("catch (global::System.Exception ex)");
            generatedText.Should().Contain("new global::System.ArgumentNullException(");
            // Parameterless Ping must not carry an argument-logging call.
            var pingSection = generatedText.Substring(generatedText.IndexOf("void Ping", StringComparison.Ordinal));
            pingSection.Should().NotContain("OnLogArguments?.Invoke");
        }

        [Fact]
        public void Driver_NamespacedSource_DeduplicatesUsings()
        {
            var source = """
                using System;
                using NetDecorator;

                namespace Sample
                {
                    public interface IGreeter
                    {
                        string Greet(string name);
                    }

                    public class MyDecorator : IDecorator
                    {
                        public ExecutionHandler ExecutionHandler { get; } = new ExecutionHandler
                        {
                            OnStart = (className, methodName) => methodName,
                            OnStop = (state, className, methodName) => { }
                        };
                    }

                    [GenerateDecorator(typeof(MyDecorator))]
                    public class Greeter : IGreeter
                    {
                        public string Greet(string name) => name;
                    }
                }
                """;

            var (generated, compilationErrors) = RunGenerator(source);

            compilationErrors.Should().BeEmpty();
            generated.Should().ContainSingle();
            var generatedText = generated[0];
            // Decorator and interface share the Sample namespace: exactly one using.
            generatedText.Split("using Sample;").Should().HaveCount(2);
            generatedText.Split("using System;").Should().HaveCount(2);
            generatedText.Should().Contain("namespace Sample");
        }

        [Fact]
        public void Driver_FakeGenerateDecoratorAttribute_IsIgnored()
        {
            var source = """
                using System;
                using Fake;

                namespace Fake
                {
                    public class GenerateDecoratorAttribute : Attribute
                    {
                        public GenerateDecoratorAttribute(Type decorator) { }
                    }
                }

                public interface IGreeter
                {
                    string Greet(string name);
                }

                [GenerateDecorator(typeof(object))]
                public class Greeter : IGreeter
                {
                    public string Greet(string name) => name;
                }
                """;

            var (generated, _) = RunGenerator(source);

            generated.Should().BeEmpty();
        }

        private static (string[] Sources, ImmutableArray<Diagnostic> CompilationErrors) RunGenerator(string source)
        {
            var tree = CSharpSyntaxTree.ParseText(source);
            var references = new List<MetadataReference>
            {
                MetadataReference.CreateFromFile(typeof(IDecorator).Assembly.Location)
            };
            var trustedPlatformAssemblies = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
            if (!string.IsNullOrEmpty(trustedPlatformAssemblies))
            {
                foreach (var path in trustedPlatformAssemblies.Split(Path.PathSeparator))
                    references.Add(MetadataReference.CreateFromFile(path));
            }

            var compilation = CSharpCompilation.Create(
                "GeneratorDriverTests",
                new[] { tree },
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var driver = CSharpGeneratorDriver.Create(ImmutableArray.Create<ISourceGenerator>(new DecoratorGenerator()));
            var result = driver.RunGenerators(compilation).GetRunResult();
            var generatedTexts = result.Results.Single().GeneratedSources.Select(s => s.SourceText.ToString()).ToArray();

            var outputCompilation = compilation.AddSyntaxTrees(
                generatedTexts.Select(text => CSharpSyntaxTree.ParseText(text)));
            var compilationErrors = outputCompilation.GetDiagnostics()
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .ToImmutableArray();

            return (generatedTexts, compilationErrors);
        }
    }
}
