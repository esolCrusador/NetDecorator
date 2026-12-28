using System.Collections.Immutable;
using FluentAssertions;
using Microsoft.CodeAnalysis;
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
        void Ping();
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

        public void Ping()
        {
        }
    }

    /// <summary>Records every hook invocation. The method name is carried as session state.</summary>
    public class RecordingDecorator : IDecorator
    {
        public RecordingDecorator(bool logArguments = true) => LogArgumentsEnabled = logArguments;

        public bool LogArgumentsEnabled { get; }

        public List<string> Events { get; } = new();

        public List<NamedArgument[]> ArgumentLogs { get; } = new();

        public List<NamedArgument[]> ExceptionArgumentLogs { get; } = new();

        public ExecutionHandler OnExecution() => new()
        {
            OnStart = (className, methodName) =>
            {
                Events.Add($"start:{className}.{methodName}");
                return methodName;
            },
            OnLogArguments = LogArgumentsEnabled
                ? (state, arguments) =>
                {
                    ArgumentLogs.Add(arguments);
                    Events.Add($"args:{state}");
                }
                : null,
            OnResult = (state, result) => Events.Add($"result:{state}={result}"),
            OnException = (state, exception, arguments) =>
            {
                Events.Add($"ex:{state}:{exception.Message}");
                ExceptionArgumentLogs.Add(arguments);
            },
            OnStop = state => Events.Add($"stop:{state}")
        };
    }

    [Trait("Category", "Fast")]
    public class DecoratorGeneratorTests
    {
        private static GreeterDecorated CreateDecorated(RecordingDecorator decorator) =>
            new(new Greeter(), decorator);

        [Fact]
        public void SyncCall_DelegatesLogsArgumentsAndResult()
        {
            var decorator = new RecordingDecorator(logArguments: true);
            var decorated = CreateDecorated(decorator);

            var result = decorated.Greet("World");

            result.Should().Be("Hello World");
            decorator.Events.Should().ContainInOrder("start:Greeter.Greet", "args:Greet", "result:Greet=Hello World", "stop:Greet");
            decorator.ArgumentLogs.Should().ContainSingle()
                .Which.Should().ContainSingle().Which.Should().Be(new NamedArgument("name", "World"));
            decorator.ExceptionArgumentLogs.Should().BeEmpty();
        }

        [Fact]
        public async Task AsyncCall_DelegatesLogsArgumentsAndResult()
        {
            var decorator = new RecordingDecorator(logArguments: true);
            var decorated = CreateDecorated(decorator);

            var result = await decorated.GreetAsync("World");

            result.Should().Be("Hello World");
            decorator.Events.Should().ContainInOrder("start:Greeter.GreetAsync", "args:GreetAsync", "result:GreetAsync=Hello World", "stop:GreetAsync");
        }

        [Fact]
        public void Exception_ForwardsAndLogsArguments()
        {
            var decorator = new RecordingDecorator(logArguments: true);
            var decorated = CreateDecorated(decorator);

            var act = () => decorated.Greet("boom");

            act.Should().Throw<InvalidOperationException>().WithMessage("boom");
            decorator.Events.Should().ContainInOrder("start:Greeter.Greet", "args:Greet", "ex:Greet:boom", "stop:Greet");
            decorator.ExceptionArgumentLogs.Should().ContainSingle()
                .Which.Should().ContainSingle().Which.Should().Be(new NamedArgument("name", "boom"));
        }

        [Fact]
        public void NullOnLogArguments_StillWorksAndNeverLogsArguments()
        {
            var decorator = new RecordingDecorator(logArguments: false);
            var decorated = CreateDecorated(decorator);

            var result = decorated.Greet("World");

            result.Should().Be("Hello World");
            decorator.Events.Should().ContainInOrder("start:Greeter.Greet", "result:Greet=Hello World", "stop:Greet");
            decorator.ArgumentLogs.Should().BeEmpty();
        }

        [Fact]
        public void ParameterlessVoidCall_EmitsNoArgumentLog()
        {
            var decorator = new RecordingDecorator(logArguments: true);
            var decorated = CreateDecorated(decorator);

            decorated.Ping();

            decorator.Events.Should().ContainInOrder("start:Greeter.Ping", "stop:Ping");
            decorator.ArgumentLogs.Should().BeEmpty();
        }

        [Fact]
        public void ToNoneGeneric_MapsAllDelegates()
        {
            var events = new List<string>();
            var handler = new ExecutionHandler<string>
            {
                OnStart = (className, methodName) => { events.Add($"start:{methodName}"); return "session"; },
                OnLogArguments = (state, arguments) => events.Add($"args:{state}:{arguments.Length}"),
                OnResult = (state, result) => events.Add($"result:{state}={result}"),
                OnException = (state, exception, arguments) => events.Add($"ex:{state}:{exception.Message}:{arguments.Length}"),
                OnStop = state => events.Add($"stop:{state}")
            };

            var noneGeneric = handler.ToNoneGeneric();
            var state = noneGeneric.OnStart("Greeter", "Greet");
            noneGeneric.OnLogArguments!(state, new NamedArgument("name", "World"));
            noneGeneric.OnResult(state, "Hello World");
            noneGeneric.OnException(state, new InvalidOperationException("boom"), new NamedArgument("name", "boom"));
            noneGeneric.OnStop(state);

            events.Should().ContainInOrder("start:Greet", "args:session:1", "result:session=Hello World", "ex:session:boom:1", "stop:session");
            noneGeneric.Should().BeSameAs(handler.ToNoneGeneric());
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
                    void Ping();
                }

                public class MyDecorator : IDecorator
                {
                    public ExecutionHandler OnExecution() => new ExecutionHandler
                    {
                        OnStart = (className, methodName) => methodName,
                        OnResult = (state, result) => { },
                        OnException = (state, exception, arguments) => { },
                        OnStop = state => { }
                    };
                }

                [GenerateDecorator(typeof(MyDecorator))]
                public class Greeter : IGreeter
                {
                    public string Greet(string name) => name;
                    public Task<string> GreetAsync(string name) => Task.FromResult(name);
                    public void Ping() { }
                }
                """;

            var (generated, compilationErrors) = RunGenerator(source);

            compilationErrors.Should().BeEmpty();
            generated.Should().ContainSingle();
            var generatedText = generated[0];
            generatedText.Should().Contain("using NetDecorator;");
            generatedText.Should().Contain("public class GreeterDecorated : IGreeter");
            generatedText.Should().Contain("executionHandler.OnLogArguments?.Invoke(decoratorState, new NamedArgument(\"name\", (object?)name));");
            // Parameterless Ping must not carry an argument-logging call.
            var pingSection = generatedText.Substring(generatedText.IndexOf("void Ping", StringComparison.Ordinal));
            pingSection.Should().NotContain("OnLogArguments?.Invoke");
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
