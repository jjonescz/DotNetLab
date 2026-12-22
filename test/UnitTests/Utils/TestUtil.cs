using DotNetLab.Lab;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DotNetLab;

internal static class TestUtil
{
#pragma warning disable RS0030 // Do not use banned APIs - TestUtil provides the safe test wrappers
    extension(CompiledFileLazyResult result)
    {
        public string GetText(MessageKind expectedKind = MessageKind.Normal)
        {
            Assert.AreEqual(expectedKind, result.Metadata?.MessageKind ?? MessageKind.Normal, result.Text);
            return result.Text;
        }
    }

    extension(CompiledFileOutput output)
    {
        public bool IsLoaded => output.Text is not null;

        public async Task<string> LoadTextAsync(MessageKind expectedKind = MessageKind.Normal)
        {
            var result = await output.LoadAsync();
            Assert.AreEqual(expectedKind, (result.Metadata ?? output.Metadata)?.MessageKind ?? MessageKind.Normal, result.Text);
            return result.Text;
        }
    }
#pragma warning restore RS0030

    extension(CompiledFile file)
    {
        public Task<string> LoadOutputTextAsync(string outputType, MessageKind expectedKind = MessageKind.Normal)
        {
            return file.GetRequiredOutput(outputType).LoadTextAsync(expectedKind);
        }
    }

    extension(CompiledAssembly compiled)
    {
        public Task<string> LoadOutputTextAsync(string outputType, MessageKind expectedKind = MessageKind.Normal)
        {
            return compiled.GetRequiredGlobalOutput(outputType).LoadTextAsync(expectedKind);
        }

        public Task<string> LoadOutputTextAsync(string? inputFileName, string outputType, MessageKind expectedKind = MessageKind.Normal)
        {
            return compiled.GetRequiredOutput(inputFileName, outputType).LoadTextAsync(expectedKind);
        }
    }

    extension(WorkerServices)
    {
        public static IServiceProvider CreateTest(
            TestContext testContext,
            HttpMessageHandler? httpMessageHandler = null,
            Action<ServiceCollection>? configureServices = null)
        {
#pragma warning disable CS0618 // Type or member is obsolete
            var services = WorkerServices.CreateTest(httpMessageHandler, configureServicesOuter);
#pragma warning restore CS0618

            var logger = services.GetRequiredService<ILogger<TestLogging>>();
            logger.LogDebug("Running test {ClassName}.{TestName}", testContext.FullyQualifiedTestClassName, testContext.TestDisplayName);

            return services;

            void configureServicesOuter(ServiceCollection services)
            {
                services.AddLogging(builder =>
                {
                    builder.ClearProviders();
                    builder.AddProvider(new TestLoggerProvider(testContext));
                });
                services.Configure<CompilerProxyOptions>(static options =>
                {
                    options.CompilationInputLogger = static (input, services) =>
                    {
                        var slug = Compressor.Compress(SavedState.From(input));
                        var logger = services.GetRequiredService<ILogger<TestLogging>>();
                        logger.LogInformation("Compiling {Slug}", slug);
                    };
                });
                services.AddScoped<ICommandExecutor, DefaultCommandExecutor>();
                configureServices?.Invoke(services);
            }
        }
    }
}

internal sealed class TestLogging
{
    private TestLogging() { }
}
