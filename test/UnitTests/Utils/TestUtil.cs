using DotNetLab.Lab;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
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
                configureServices?.Invoke(services);
            }
        }
    }
}

internal sealed class TestLogging
{
    private TestLogging() { }
}

[TestClass]
public sealed class BannedSymbolsTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    public void BannedSymbols_AllResolve()
    {
        string? repoRoot = null;
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Join(directory.FullName, "DotNetLab.slnx")))
            {
                repoRoot = directory.FullName;
                break;
            }
        }

        Assert.IsNotNull(repoRoot);
        var bannedSymbolsPath = Path.Join(repoRoot, "test", "UnitTests", "BannedSymbols.txt");
        var lines = File.ReadAllLines(bannedSymbolsPath)
            .Where(static line => !string.IsNullOrWhiteSpace(line) && !line.TrimStart().StartsWith('#'))
            .ToArray();
        Assert.IsNotEmpty(lines);

        var compilation = CSharpCompilation.Create(
            typeof(BannedSymbolsTests).Assembly.GetName().Name,
            references: [.. RefAssemblyMetadata.All, MetadataReference.CreateFromFile(typeof(CompiledFileOutput).Assembly.Location)]);

        foreach (var line in lines)
        {
            var id = line.Split(';', 2)[0].Trim();
            var symbols = DocumentationCommentId.GetSymbolsForDeclarationId(id, compilation);
            TestContext.WriteLine($"{id} -> {string.Join(", ", symbols.Select(static s => s.ToDisplayString()))}");
            Assert.IsNotEmpty(symbols, $"Banned symbol '{id}' did not resolve to any symbol.");
        }
    }
}
