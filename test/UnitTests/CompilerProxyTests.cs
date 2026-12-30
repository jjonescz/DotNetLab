using AwesomeAssertions;
using DotNetLab.Lab;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting.Combinatorial;
using NuGet.Versioning;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace DotNetLab;

[TestClass]
public sealed class CompilerProxyTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    [DataRow("4.12.0-2.24409.2", "4.12.0-2.24409.2 (2158b591)", "9.0.0-preview.24413.5")] // preview version is downloaded from an AzDo feed
    [DataRow("4.14.0", "4.14.0-3.25262.10 (8edf7bcd)", "9.0.0-preview.25128.1")] // non-preview version is downloaded from nuget.org
    [DataRow("5.0.0-2.25472.1", "5.0.0-2.25472.1 (68435db2)", "10.0.0-preview.25429.2")]
    [DataRow("main", "-ci (<developer build>)", "main")] // a branch can be downloaded
    [DataRow("latest", "5.", "latest")] // `latest` works
    public async Task SpecifiedNuGetRoslynVersion(string version, string expectedDiagnostic, string razorVersion)
    {
        using var httpMessageHandler = new MockHttpMessageHandler(TestContext);
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);

        var compilerDependencyProvider = services.GetRequiredService<CompilerDependencyProvider>();
        await compilerDependencyProvider.UseAsync(CompilerKind.Razor, razorVersion, BuildConfiguration.Release);
        await compilerDependencyProvider.UseAsync(CompilerKind.Roslyn, version, BuildConfiguration.Release);

        if (version == "latest")
        {
            var info = await compilerDependencyProvider.GetLoadedInfoAsync(CompilerKind.Roslyn);
            NuGetVersion.TryParse(info!.Version, out var resolvedVersion).Should().BeTrue();
            resolvedVersion!.IsPrerelease.Should().BeTrue();
        }

        var compiler = services.GetRequiredService<CompilerProxy>();
        var compiled = await compiler.CompileAsync(new(new([new() { FileName = "Input.cs", Text = "#error version" }])));

        var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnosticsText);
        Assert.Contains(expectedDiagnostic, diagnosticsText);
        Assert.AreEqual(0, compiled.NumWarnings);

        // Language services should also pick up the custom compiler version.
        // There are bunch of tests that do not assert much but they verify no type load exceptions happen.
        // Some older versions of Roslyn are not compatible though (until we actually download the corresponding older DLLs
        // for language services as well but we might never actually want to support that).

        try
        {
            var languageServices = await compiler.GetLanguageServicesAsync();
            await languageServices.OnDidChangeWorkspaceAsync([new("Input.cs", "Input.cs") { NewContent = "#error version" }]);

            var markers = await languageServices.GetDiagnosticsAsync("Input.cs");
            markers.Should().Contain(m => m.Message.Contains(expectedDiagnostic));

            var semanticTokensJson = await languageServices.ProvideSemanticTokensAsync("Input.cs", null, false, TestContext.CancellationToken);
            semanticTokensJson.Should().NotBeNull();

            var codeActionsJson = await languageServices.ProvideCodeActionsAsync("Input.cs", null, TestContext.CancellationToken);
            codeActionsJson.Should().NotBeNull();
        }
        catch (Exception e) when (e is TypeLoadException or ReflectionTypeLoadException or MissingMethodException)
        {
            TestContext.WriteLine(e.ToString());
            Assert.IsTrue(expectedDiagnostic.StartsWith("4.") ||
                expectedDiagnostic.StartsWith("5.0."));
        }
    }

    [TestMethod]
    [DataRow(
        // preview version is downloaded from an AzDo feed
        "4.12.0-2.24409.2",
        "4.12.0-2.24409.2",
        "2158b59104a5fb7db33796657d4ab3231e312302",
        "roslyn",
        "https://dev.azure.com/dnceng/public/_artifacts/feed/dotnet-tools/NuGet/Microsoft.Net.Compilers.Toolset/overview/4.12.0-2.24409.2")]
    [DataRow(
        // non-preview version is downloaded from nuget.org
        "4.14.0",
        "4.14.0",
        "8edf7bcd4f1594c3d68a6a567469f41dbd33dd1b",
        "roslyn",
        "https://www.nuget.org/packages/Microsoft.Net.Compilers.Toolset/4.14.0")]
    [DataRow(
        // this is not on dotnet-tools feed; it is on a special feed that can be inferred from the build number
        "5.0.0-2.25569.105",
        "5.0.0-2.25569.105",
        "fad253f51b461736dfd3cd9c15977bb7493becef",
        "dotnet",
        "https://dev.azure.com/dnceng/public/_artifacts/feed/darc-pub-dotnet-dotnet-fad253f5/NuGet/Microsoft.Net.Compilers.Toolset/overview/5.0.0-2.25569.105")]
    public async Task SpecifiedNuGetRoslynVersion_Info(string version, string expectedVersion, string expectedCommit, string expectedRepoName, string expectedVersionLink)
    {
        using var httpMessageHandler = new MockHttpMessageHandler(TestContext);
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);

        var dependencyProvider = services.GetRequiredService<CompilerDependencyProvider>();

        await dependencyProvider.UseAsync(CompilerKind.Roslyn, version, BuildConfiguration.Release);

        var info = await dependencyProvider.GetLoadedInfoAsync(CompilerKind.Roslyn);

        info.Should().NotBeNull();
        info.Version.Should().Be(expectedVersion);
        info.Commit.Hash.Should().Be(expectedCommit);
        info.Commit.RepoUrl.Should().Be($"https://github.com/dotnet/{expectedRepoName}");
        info.VersionLink.Should().Be(expectedVersionLink);
    }

    [TestMethod]
    [DataRow("4.11.0-3.24352.2", "92051d4c", "9.0.0-preview.24413.5")]
    [DataRow("4.10.0-1.24076.1", "e1c36b10", "9.0.0-preview.24270.1")]
    [DataRow("5.0.0-1.25252.6", "b6ec1031", "10.0.0-preview.25523.111")]
    public async Task SpecifiedNuGetRoslynVersion_WithConfiguration(string roslynVersion, string expectedRoslynCommit, string razorVersion)
    {
        using var httpMessageHandler = new MockHttpMessageHandler(TestContext);
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);

        var compilerDependencyProvider = services.GetRequiredService<CompilerDependencyProvider>();
        await compilerDependencyProvider.UseAsync(CompilerKind.Roslyn, roslynVersion, BuildConfiguration.Release);
        await compilerDependencyProvider.UseAsync(CompilerKind.Razor, razorVersion, BuildConfiguration.Release);

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = "#error version" }]))
            {
                Configuration = """
                    Config.CSharpParseOptions(options => options
                        .WithLanguageVersion(LanguageVersion.CSharp10));
                    """,
            });

        var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual($"""
            (1,8): error CS1029: #error: 'version'
                #error version

            (1,8): error CS8304: Compiler version: '{roslynVersion} ({expectedRoslynCommit})'. Language version: 10.0.
                #error version
            """.ReplaceLineEndings(), diagnosticsText);
    }

    /// <summary>
    /// <see href="https://github.com/jjonescz/DotNetLab/issues/102"/>
    /// </summary>
    [TestMethod]
    [DataRow("5.0.0-2.25451.107", "2db1f5ee", "10.0.0-preview.25429.2")]
    public async Task SpecifiedNuGetRoslynVersion_WithNonEnglishCulture(string version, string commit, string razorVersion)
    {
        var culture = new CultureInfo("cs");
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;

            using var httpMessageHandler = new MockHttpMessageHandler(TestContext);
            var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);

            var compilerDependencyProvider = services.GetRequiredService<CompilerDependencyProvider>();
            await compilerDependencyProvider.UseAsync(CompilerKind.Razor, razorVersion, BuildConfiguration.Release);
            await compilerDependencyProvider.UseAsync(CompilerKind.Roslyn, version, BuildConfiguration.Release);

            var compiled = await services.GetRequiredService<CompilerProxy>()
                .CompileAsync(new(new([new() { FileName = "Input.cs", Text = "#error version" }])));

            var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
            TestContext.WriteLine(diagnosticsText);
            Assert.AreEqual($"""
                (1,8): error CS1029: #error: 'version'
                    #error version

                (1,8): error CS8304: Compiler version: '{version} ({commit})'. Language version: preview.
                    #error version
                """.ReplaceLineEndings(), diagnosticsText);

            // TODO: This happens because we currently don't download satellite resource assemblies
            // so we use the built-in Roslyn version for the message formats instead of the specified Roslyn version
            // which can lead to mismatches like here (this error message would be visible in the IDE, for example).
            var errorMessage = compiled.Diagnostics[1].Message;
            TestContext.WriteLine(errorMessage);
            Assert.StartsWith("""
                Failed to format diagnostic (Title: '', MessageFormat: '
                """, errorMessage);
            Assert.EndsWith("""
                '): System.FormatException: Index (zero based) must be greater than or equal to zero and less than the size of the argument list.
                """, errorMessage);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    [TestMethod]
    public async Task SpecifiedNuGetRoslynVersion_CompilerCrash()
    {
        // https://github.com/dotnet/roslyn/issues/78042
        var source = """
            using System;
            using System.Text;

            var sb = new StringBuilder("Info: ");
            StringBuilder.Inspect(sb);

            public static class Extensions
            {
                extension(StringBuilder)
                {
                    public static StringBuilder Inspect(StringBuilder sb)
                    {
                        var s = () =>
                        {
                            foreach (char c in sb.ToString())
                            {
                                Console.Write(c);
                            }
                        };
                        s();
                        return sb;
                    }
                }
            }
            """;

        var version = "5.0.0-1.25206.1";

        using var httpMessageHandler = new MockHttpMessageHandler(TestContext);
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);

        var compilerDependencyProvider = services.GetRequiredService<CompilerDependencyProvider>();
        await compilerDependencyProvider.UseAsync(CompilerKind.Razor, "9.0.0-preview.25128.1", BuildConfiguration.Release);
        await compilerDependencyProvider.UseAsync(CompilerKind.Roslyn, version, BuildConfiguration.Release);

        var compiler = services.GetRequiredService<CompilerProxy>();
        var compiled = await compiler.CompileAsync(new(new([new() { FileName = "Input.cs", Text = source }])));

        var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual(string.Empty, diagnosticsText);

        var runText = await compiled.LoadOutputTextAsync("run", MessageKind.Special);
        Assert.StartsWith("System.NullReferenceException:", runText);
        Assert.Contains("Microsoft.Cci.MetadataWriter.CheckNameLength", runText);

        // Tree output is independent and doesn't crash.
        var treeText = await compiled.LoadOutputTextAsync("Input.cs", "tree");
        Assert.Contains("CompilationUnitSyntax", treeText);
    }

    [TestMethod]
    [DataRow("9.0.0-preview.24413.5", true)]
    [DataRow("9.0.0-preview.25128.1")]
    [DataRow("10.0.0-preview.25252.1")]
    [DataRow("10.0.0-preview.25264.1")]
    [DataRow("10.0.0-preview.25311.107")]
    [DataRow("10.0.0-preview.25314.101")]
    [DataRow("10.0.0-preview.25429.2")]
    [DataRow("10.4.0-preview.26257.103")]
    [DataRow("main")] // test that we can download a branch
    [DataRow("latest")] // `latest` works
    public async Task SpecifiedNuGetRazorVersion(string version, bool sgUnsupported = false)
    {
        using var httpMessageHandler = new MockHttpMessageHandler(TestContext);
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);

        await services.GetRequiredService<CompilerDependencyProvider>()
            .UseAsync(CompilerKind.Razor, version, BuildConfiguration.Release);

        (bool UseApi, bool ExpectedErrors)[] runs = sgUnsupported
            ? [(UseApi: false, ExpectedErrors: true), (UseApi: true, ExpectedErrors: false)]
            : [(UseApi: false, ExpectedErrors: false)];

        foreach (var run in runs)
        {
            var compilationInput = new CompilationInput(new([new() { FileName = "TestComponent.razor", Text = "test" }]));

            string? expectedError = null;

            if (run.UseApi)
            {
                Assert.IsFalse(run.ExpectedErrors);
                compilationInput = compilationInput with { RazorToolchain = RazorToolchain.InternalApi };
            }
            else if (run.ExpectedErrors)
            {
                expectedError = """
                    System.NotSupportedException: The selected version of Razor source generator does not support obtaining information about Razor internals.
                    You can try selecting different Razor toolchain in Settings / Advanced.
                    """;
            }

            var compiled = await services.GetRequiredService<CompilerProxy>().CompileAsync(compilationInput);

            var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
            TestContext.WriteLine("Diagnostics:");
            TestContext.WriteLine(diagnosticsText);
            TestContext.WriteLine(string.Empty);
            Assert.AreEqual(string.Empty, diagnosticsText);

            var cSharpText = await compiled.LoadOutputTextAsync("cs");
            TestContext.WriteLine("C#:");
            TestContext.WriteLine(cSharpText);
            TestContext.WriteLine(string.Empty);
            Assert.Contains("class TestComponent", cSharpText);

            var syntaxText = await compiled.Files.First().Value.LoadOutputTextAsync("syntax");
            TestContext.WriteLine("Syntax:");
            TestContext.WriteLine(syntaxText);
            TestContext.WriteLine(string.Empty);
            Assert.Contains(expectedError ?? "RazorDocument", syntaxText);

            var irText = await compiled.Files.First().Value.LoadOutputTextAsync("ir");
            TestContext.WriteLine("IR:");
            TestContext.WriteLine(irText);
            TestContext.WriteLine(string.Empty);
            Assert.Contains(expectedError ?? "component.1.0", irText);
            Assert.Contains(expectedError ?? "TestComponent", irText);

            var htmlText = await compiled.Files.First().Value.LoadOutputTextAsync("html", run.ExpectedErrors ? MessageKind.Special : MessageKind.Normal);
            TestContext.WriteLine("HTML:");
            TestContext.WriteLine(htmlText);
            TestContext.WriteLine(string.Empty);
            Assert.Contains(expectedError ?? "test", htmlText);
        }
    }

    [TestMethod]
    [DataRow(RazorToolchain.SourceGenerator, RazorStrategy.Runtime, false)]
    [DataRow(RazorToolchain.SourceGenerator, RazorStrategy.Runtime, true)]
    [DataRow(RazorToolchain.InternalApi, RazorStrategy.Runtime, false)]
    [DataRow(RazorToolchain.InternalApi, RazorStrategy.Runtime, true)]
    [DataRow(RazorToolchain.InternalApi, RazorStrategy.DesignTime, false)]
    [DataRow(RazorToolchain.InternalApi, RazorStrategy.DesignTime, true)]
    public async Task SpecifiedRazorOptions(RazorToolchain toolchain, RazorStrategy strategy, bool showDeclarationDocument)
    {
        using var httpMessageHandler = new MockHttpMessageHandler(TestContext);
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);

        // Design-time was removed in https://github.com/dotnet/roslyn/pull/83510.
        if (strategy == RazorStrategy.DesignTime)
        {
            await services.GetRequiredService<CompilerDependencyProvider>()
                .UseAsync(CompilerKind.Razor, "10.0.0-preview.25429.2", BuildConfiguration.Release);
        }

        string code = """
            <div>@Param</div>
            @if (Param == 0)
            {
                <TestComponent Param="1" />
            }

            @code {
                [Parameter] public int Param { get; set; } = 42;
            }
            """;

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "TestComponent.razor", Text = code }]))
            {
                RazorToolchain = toolchain,
                RazorStrategy = strategy,
                Preferences = CompilationPreferences.Default with { ShowDeclarationDocument = showDeclarationDocument },
            });

        var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual(string.Empty, diagnosticsText);

        var cSharpText = await compiled.LoadOutputTextAsync("cs");
        TestContext.WriteLine(cSharpText);
        Assert.Contains("class TestComponent", cSharpText);
        Assert.Contains("AddComponentParameter", cSharpText);

        var generatedCSharpText = await compiled.LoadOutputTextAsync("TestComponent.razor", "gcs");
        TestContext.WriteLine(generatedCSharpText);
        if (showDeclarationDocument && toolchain == RazorToolchain.InternalApi && strategy == RazorStrategy.Runtime)
        {
            Assert.AreEqual(string.Empty, generatedCSharpText);
        }
        else
        {
            Assert.Contains("class TestComponent", generatedCSharpText);
            if (toolchain == RazorToolchain.SourceGenerator && showDeclarationDocument)
            {
                Assert.Contains("public int Param", generatedCSharpText);
                Assert.DoesNotContain("BuildRenderTree", generatedCSharpText);
            }
            else
            {
                Assert.Contains("BuildRenderTree", generatedCSharpText);
            }
        }

        var htmlText = await compiled.Files.Single().Value.LoadOutputTextAsync("html");
        TestContext.WriteLine(htmlText);
        Assert.AreEqual("<div>42</div>", htmlText);
    }

    [TestMethod]
    [DataRow(RazorToolchain.SourceGenerator)]
    [DataRow(RazorToolchain.InternalApi)]
    public async Task RazorDeclarationDocument_Diagnostics(RazorToolchain toolchain)
    {
        var services = WorkerServices.CreateTest(TestContext);
        var compiler = services.GetRequiredService<CompilerProxy>();
        var input = new CompilationInput(new([new() { FileName = "TestComponent.razor", Text = "<UnknownComponent />" }]))
        {
            RazorToolchain = toolchain,
        };

        var implementation = await compiler.CompileAsync(input);
        var declaration = await compiler.CompileAsync(input with
        {
            Preferences = CompilationPreferences.Default with { ShowDeclarationDocument = true },
        });

        var diagnostics = await implementation.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        Assert.Contains("RZ10012", diagnostics);
        Assert.AreEqual(diagnostics, await declaration.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType));

        var razorDiagnostics = await implementation.LoadOutputTextAsync("TestComponent.razor", "razorErrors");
        Assert.Contains("RZ10012", razorDiagnostics);
        Assert.AreEqual(razorDiagnostics, await declaration.LoadOutputTextAsync("TestComponent.razor", "razorErrors"));

        foreach (var compiled in new[] { implementation, declaration })
        {
            var diagnostic = Assert.ContainsSingle(compiled
                .GetDiagnosticsForFile("TestComponent.razor", configuration: false)
                .Where(static d => d.Data.Id == "RZ10012"));
            Assert.AreEqual("/TestComponent.razor", diagnostic.FilePath);
            var marker = diagnostic.ToMarkerData();
            Assert.AreEqual(1, marker.StartLineNumber);
            Assert.AreEqual(1, marker.StartColumn);
            Assert.AreEqual(1, marker.EndLineNumber);
            Assert.AreEqual(21, marker.EndColumn);
        }
    }

    [TestMethod]
    [DataRow(RazorToolchain.SourceGenerator, RazorStrategy.Runtime)]
    [DataRow(RazorToolchain.InternalApi, RazorStrategy.Runtime)]
    [DataRow(RazorToolchain.InternalApi, RazorStrategy.DesignTime)]
    public async Task RazorImports(RazorToolchain toolchain, RazorStrategy strategy)
    {
        using var httpMessageHandler = new MockHttpMessageHandler(TestContext);
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new(
            [
                new() { FileName = "TestComponent.razor", Text = "@{ _ = new HttpClient(); }" },
                new() { FileName = "_Imports.razor", Text = "@using System.Net.Http" },
            ]))
            {
                RazorToolchain = toolchain,
                RazorStrategy = strategy,
            });

        var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual(string.Empty, diagnosticsText);
    }

    [TestMethod, CombinatorialData]
    public async Task ConfigurationFile(bool loadAssembliesFromDisk)
    {
        using var httpMessageHandler = new MockHttpMessageHandler(TestContext);
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler, services =>
            services.Configure<CompilerProxyOptions>(options => options.LoadAssembliesFromDisk = loadAssembliesFromDisk));

        var source = "unsafe { int* p = null; }";

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = source }]))
            {
                Configuration = """
                    Config.CSharpCompilationOptions(options => options
                        .WithAllowUnsafe(false));
                    """,
            });

        var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual("""
            (1,1): error CS0227: Unsafe code may only appear if compiling with /unsafe
                unsafe { int* p = null; }
            """.ReplaceLineEndings(), diagnosticsText);

        // Changing configuration should work.
        compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = source }]))
            {
                Configuration = """
                    Config.CSharpCompilationOptions(options => options
                        .WithAllowUnsafe(true));
                    """,
            });

        diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual(string.Empty, diagnosticsText);
    }

    /// <summary>
    /// Built-in assemblies should be downloaded only when needed and at most once.
    /// </summary>
    [TestMethod, CombinatorialData]
    public async Task BuiltInAssemblyDownloads(bool customCompiler, bool configuration)
    {
        using var mockHandler = new MockHttpMessageHandler(TestContext);
        using var httpMessageHandler = new AsyncRecordingHandler(mockHandler);
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);

        if (customCompiler)
        {
            // Forces a separate load context without overriding any of the built-in assemblies.
            services.GetRequiredService<DependencyRegistry>().Set(this, static () => Task.FromResult(ImmutableArray<AssemblyRecipe>.Empty));
        }

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = "class C;" }]))
            {
                Configuration = configuration ? "Config.CSharpCompilationOptions(options => options);" : null,
            });

        Assert.AreEqual(string.Empty, await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType));

        httpMessageHandler.RequestedPaths.Should().OnlyHaveUniqueItems();
        Assert.AreEqual(customCompiler || configuration, !httpMessageHandler.RequestedPaths.IsEmpty);
    }

    /// <summary>
    /// A failed download of built-in assemblies should not prevent later compilations from succeeding.
    /// </summary>
    [TestMethod, CombinatorialData]
    public async Task BuiltInAssemblyDownloads_Retry(bool customCompiler)
    {
        using var mockHandler = new MockHttpMessageHandler(TestContext);
        using var httpMessageHandler = new AsyncRecordingHandler(mockHandler) { FailRequests = true };
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);

        if (customCompiler)
        {
            // Forces a separate load context without overriding any of the built-in assemblies.
            services.GetRequiredService<DependencyRegistry>().Set(this, static () => Task.FromResult(ImmutableArray<AssemblyRecipe>.Empty));
        }

        var compiler = services.GetRequiredService<CompilerProxy>();
        var input = new CompilationInput(new([new() { FileName = "Input.cs", Text = "class C;" }]))
        {
            Configuration = "Config.CSharpCompilationOptions(options => options);",
        };

        var compiled = await compiler.CompileAsync(input);
        Assert.Contains(AsyncRecordingHandler.FailureMessage, await compiled.LoadOutputTextAsync("fail"));

        httpMessageHandler.FailRequests = false;

        compiled = await compiler.CompileAsync(input);
        Assert.AreEqual(string.Empty, await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType));
    }

    [TestMethod, CombinatorialData]
    public async Task RoslynTestDiagnosticFormat(BuildConfiguration? customRoslynVersion)
    {
        using var httpMessageHandler = new MockHttpMessageHandler(TestContext);
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);

        if (customRoslynVersion is { } c)
        {
            var compilerDependencyProvider = services.GetRequiredService<CompilerDependencyProvider>();
            await compilerDependencyProvider.UseAsync(CompilerKind.Roslyn, "main", c);
        }

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = "#error test" }]))
            {
                Preferences = CompilationPreferences.Default with { RoslynTestDiagnosticFormat = true },
            });

        var diagnosticsOutput = compiled.GetRequiredGlobalOutput(CompiledAssembly.DiagnosticsOutputType);
        Assert.AreEqual(CompiledAssembly.CSharpLanguageId, diagnosticsOutput.Language);
        Assert.IsFalse(diagnosticsOutput.IsLoaded);
        Assert.AreEqual("""
            // (1,8): error CS1029: #error: 'test'
            // #error test
            Diagnostic(ErrorCode.ERR_ErrorDirective, "test").WithArguments("test").WithLocation(1, 8)
            """.ReplaceLineEndings(), await diagnosticsOutput.LoadTextAsync());
    }

    [TestMethod]
    public async Task ConfigurationFile_ErrorOutputLoadsOnDemand()
    {
        using var httpMessageHandler = new MockHttpMessageHandler(TestContext);
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);
        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = "class C;" }]))
            {
                Configuration = """
                    #error configuration
                    return;
                    """,
            });

        Assert.AreEqual(1, compiled.NumErrors);
        var diagnosticsOutput = compiled.GetRequiredGlobalOutput(CompiledAssembly.DiagnosticsOutputType);
        Assert.IsFalse(diagnosticsOutput.IsLoaded);
        Assert.Contains("/Configuration.cs(1,8): error CS1029: #error: 'configuration'", await diagnosticsOutput.LoadTextAsync());
    }

    [TestMethod]
    public async Task ConfigurationFile_MakeMemberMissing()
    {
        using var httpMessageHandler = new MockHttpMessageHandler(TestContext);
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);

        var source = "class C;";

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = source }]))
            {
                Configuration = """
                    Config.CSharpCompilation(comp =>
                    {
                        comp = comp.Clone();
                        comp.MakeTypeMissing(SpecialType.System_Object);
                        return comp;
                    });
                    """,
            });

        var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual("""
            (1,7): error CS0518: Predefined type 'System.Object' is not defined or imported
                class C;

            (1,7): error CS1729: 'object' does not contain a constructor that takes 0 arguments
                class C;
            """.ReplaceLineEndings(), diagnosticsText);
    }

    [TestMethod]
    public async Task DecompileExtension()
    {
        var services = WorkerServices.CreateTest(TestContext);

        string code = """
            static class E
            {
                public static int M(this int x) => x;
            }
            """;

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = code }])));

        var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual(string.Empty, diagnosticsText);

        var cSharpText = await compiled.LoadOutputTextAsync("cs");
        TestContext.WriteLine(cSharpText);
        Assert.Contains("[Extension]", cSharpText);
    }

    [TestMethod]
    public async Task Interceptor_EmitOnlyWarning()
    {
        var services = WorkerServices.CreateTest(TestContext);

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([
                new()
                {
                    FileName = "Program.cs",
                    Text = """
                        #:property InterceptorsNamespaces=global

                        class C
                        {
                            public void Method1(string? param1) => throw null!;

                            public string Method2() => throw null!;
                        }

                        static class Program
                        {
                            public static void Main()
                            {
                                var c = new C();
                                c.Method1("call site");
                                _ = c.Method2();
                            }
                        }
                        """.ReplaceLineEndings("\n"),
                },
                new()
                {
                    FileName = "Interceptor.cs",
                    Text = """
                        using System.Runtime.CompilerServices;

                        static class D
                        {
                            [InterceptsLocation(1, "KgSOi1BstwfmjCKROmLsxfoAAABQcm9ncmFtLmNz")] // 1
                            public static void Interceptor1(this C s, string param2) => throw null!;

                            [InterceptsLocation(1, "KgSOi1BstwfmjCKROmLsxR4BAABQcm9ncmFtLmNz")] // 2
                            public static string? Interceptor2(this C s) => throw null!;
                        }

                        namespace System.Runtime.CompilerServices
                        { 
                            [AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
                            public sealed class InterceptsLocationAttribute : Attribute
                            {
                                public InterceptsLocationAttribute(int version, string data) { }
                            }
                        }
                        """.ReplaceLineEndings("\n"),
                },
            ])));

        var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual("""
            (5,6): warning CS9159: Nullability of reference types in type of parameter 'param2' doesn't match interceptable method 'C.Method1(string?)'.
                    [InterceptsLocation(1, "KgSOi1BstwfmjCKROmLsxfoAAABQcm9ncmFtLmNz")] // 1

            (8,6): warning CS9158: Nullability of reference types in return type doesn't match interceptable method 'C.Method2()'.
                    [InterceptsLocation(1, "KgSOi1BstwfmjCKROmLsxR4BAABQcm9ncmFtLmNz")] // 2
            """.ReplaceLineEndings(), diagnosticsText);
    }

    [TestMethod]
    public void DefaultCSharpDecompilerSettings()
    {
        var settings = Compiler.DefaultCSharpDecompilerSettings;

        // All properties except few should be false.
        var trueProperties = new List<string>();
        foreach (var property in settings.GetType().GetProperties())
        {
            // Skip known non-boolean properties.
            if (property.Name == nameof(settings.CSharpFormattingOptions))
            {
                continue;
            }

            Assert.AreEqual(typeof(bool), property.PropertyType);
            var value = (bool)property.GetValue(settings)!;
            if (value) trueProperties.Add(property.Name);
        }

        HashSet<string> expectedTrueProperties =
        [
            "AlwaysUseBraces",
            "UsingDeclarations",
            "UseDebugSymbols",
            "ShowXmlDocumentation",
            "DecompileMemberBodies",
            "AssumeArrayLengthFitsIntoInt32",
            "IntroduceIncrementAndDecrement",
            "MakeAssignmentExpressions",
            "ThrowOnAssemblyResolveErrors",
            "ApplyWindowsRuntimeProjections",
            "AutoLoadAssemblyReferences",
            "UseSdkStyleProjectFormat",
            "LoadInMemory",
        ];

        trueProperties.RemoveAll(expectedTrueProperties.Remove);

        assertEmpty(trueProperties);
        assertEmpty(expectedTrueProperties);

        static void assertEmpty(ICollection<string> collection,
            [CallerArgumentExpression(nameof(collection))] string e = "collection")
        {
            if (collection.Count > 0)
            {
                var text = collection
                    .Select(p => $"""
                    "{p}"
                    """)
                    .JoinToString(", ");
                Assert.Fail($"Unexpected items in {e} ({collection.Count}): {text}");
            }
        }
    }

    [TestMethod]
    public async Task ILDecompilationUsesSpacesForIndentation()
    {
        using var httpMessageHandler = new MockHttpMessageHandler(TestContext);
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);
        var compiler = services.GetRequiredService<CompilerProxy>();

        var code = """
public class C
{
    public static void Main()
    {
        System.Console.WriteLine("Hello, World!");
    }
}
""";

        var compiled = await compiler.CompileAsync(new(new([new() { FileName = "Program.cs", Text = code }])));

        string ilText = await compiled.LoadOutputTextAsync("il");
        Assert.DoesNotContain("\t", ilText);

        // Verify that the IL contains expected content
        Assert.Contains(".method", ilText);
        Assert.Contains("Main", ilText);

        // Count leading spaces on each indented line and verify they are multiples of 4
        var indentedLines = ilText.Split('\n').Where(line => line.StartsWith(" ") && line.Length > 1).ToArray();
        bool found4Spaces = false;
        bool found8Spaces = false;
        for (int i = 0; i < indentedLines.Length; i++)
        {
            int leadingSpaces = countLeadingSpaces(indentedLines[i]);
            if (leadingSpaces == 4)
            {
                found4Spaces = true;
            }
            else if (leadingSpaces == 8)
            {
                found8Spaces = true;
            }

            Assert.AreEqual(0, leadingSpaces % 4, "All lines should be indented by a multiple of 4 spaces");
        }

        Assert.IsTrue(found4Spaces);
        Assert.IsTrue(found8Spaces);

        return;

        static int countLeadingSpaces(string line)
        {
            int currentPos = 0;
            while (currentPos < line.Length && line[currentPos] == ' ')
            {
                currentPos++;
            }

            return currentPos;
        }
    }

    [TestMethod, CombinatorialData]
    public async Task Directives_Configuration(bool debug)
    {
        var services = WorkerServices.CreateTest(TestContext);

        var source = $"""
            #:property Configuration={(debug ? "Debug" : "Release")}
            System.Console.WriteLine("Hi");
            """;

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = source }])));

        var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual(string.Empty, diagnosticsText);

        var ilText = await compiled.LoadOutputTextAsync("il");
        TestContext.WriteLine(ilText);
        Assert.AreEqual(debug, ilText.Contains("nop"));
    }

    [TestMethod, CombinatorialData]
    public async Task Directives_LangVersion(bool old)
    {
        var services = WorkerServices.CreateTest(TestContext);

        var source = $"""
            #:property LangVersion={(old ? "12" : "13")}
            class C<T> where T : allows ref struct;
            """;

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = source }])));

        var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnosticsText);

        if (old)
        {
            Assert.AreEqual("""
                (2,29): error CS9202: Feature 'allows ref struct constraint' is not available in C# 12.0. Please use language version 13.0 or greater.
                    class C<T> where T : allows ref struct;
                """.ReplaceLineEndings(), diagnosticsText);
        }
        else
        {
            Assert.AreEqual(string.Empty, diagnosticsText);
        }
    }

    [TestMethod]
    [DataRow(null, false)]
    [DataRow("1", false)]
    [DataRow("2", true)]
    [DataRow("+2", true)]
    [DataRow("02", true)]
    public async Task Directives_MemorySafetyRulesVersion(string? version, bool updatedRules)
    {
        var services = WorkerServices.CreateTest(TestContext);
        var source = $$"""
            {{(version is null ? "" : $"#:property memorysafetyrulesversion={version}")}}
            #:property LangVersion=preview
            #:property AllowUnsafeBlocks=true
            class C
            {
                public static unsafe void M() { }
                public static void Main() { M(); }
            }
            """;

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = source }])));

        var diagnostics = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnostics);
        Assert.AreEqual(0, compiled.NumWarnings);
        Assert.AreEqual(updatedRules ? 1 : 0, compiled.NumErrors);
        if (updatedRules)
        {
            var diagnostic = Assert.ContainsSingle(compiled.Diagnostics);
            Assert.AreEqual("CS9362", diagnostic.Id);
            Assert.AreEqual("'C.M()' must be used in an unsafe context because it is marked as 'unsafe'", diagnostic.Message);
        }
        else
        {
            Assert.AreEqual(string.Empty, diagnostics);
        }
    }

    [TestMethod]
    [DataRow("1")]
    [DataRow("2")]
    public async Task Directives_MemorySafetyRulesVersion_UnsafeContext(string version)
    {
        var services = WorkerServices.CreateTest(TestContext);
        var source = $$"""
            #:property MemorySafetyRulesVersion={{version}}
            #:property LangVersion=preview
            #:property AllowUnsafeBlocks=true
            class C
            {
                public static unsafe void M() { }
                public static void Main() { unsafe { M(); } }
            }
            """;

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = source }])));

        Assert.AreEqual(string.Empty, await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType));
        var ilText = await compiled.LoadOutputTextAsync("il");
        TestContext.WriteLine(ilText);
        Assert.AreEqual(version == "2", ilText.Contains("System.Diagnostics.CodeAnalysis.RequiresUnsafeAttribute"));
    }

    [TestMethod]
    [DataRow("0", "CS9400")]
    [DataRow("3", "CS9400")]
    [DataRow("-1", "CS9400")]
    [DataRow("invalid", "LAB")]
    [DataRow("2147483648", "LAB")]
    public async Task Directives_MemorySafetyRulesVersion_Invalid(string value, string expectedDiagnosticId)
    {
        var services = WorkerServices.CreateTest(TestContext);
        var source = $$"""
            #:property MemorySafetyRulesVersion={{value}}
            class C { public static void Main() { } }
            """;

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = source }])));

        var diagnostic = Assert.ContainsSingle(compiled.Diagnostics);
        Assert.AreEqual(expectedDiagnosticId, diagnostic.Id);
        Assert.AreEqual(expectedDiagnosticId == "LAB" ? 0 : 1, compiled.NumErrors);
        Assert.AreEqual(expectedDiagnosticId == "LAB" ? 1 : 0, compiled.NumWarnings);
        Assert.AreEqual(expectedDiagnosticId == "LAB"
            ? $"Invalid property value '{value}'. Expected one of '1', '2'."
            : $"Invalid 'MemorySafetyRulesVersion' value: '{value}'. Accepted values are: 1, 2", diagnostic.Message);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("1")]
    [DataRow("2")]
    [DataRow("3")]
    public async Task Directives_MemorySafetyRulesVersion_OlderCompiler(string? version)
    {
        using var httpMessageHandler = new MockHttpMessageHandler(TestContext);
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);
        var dependencyProvider = services.GetRequiredService<CompilerDependencyProvider>();
        await dependencyProvider.UseAsync(CompilerKind.Razor, "10.0.0-preview.25429.2", BuildConfiguration.Release);
        await dependencyProvider.UseAsync(CompilerKind.Roslyn, "5.0.0", BuildConfiguration.Release);

        var source = $$"""
            #:property OutputType=Library
            {{(version is null ? "" : $"#:property MemorySafetyRulesVersion={version}")}}
            #:property AllowUnsafeBlocks=true
            public unsafe class C { public int* P; }
            """;

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = source }])));

        Assert.AreEqual(0, compiled.NumErrors);
        Assert.AreEqual(version is null ? 0 : 1, compiled.NumWarnings);
        if (version is null)
        {
            Assert.IsEmpty(compiled.Diagnostics);
        }
        else
        {
            var diagnostic = Assert.ContainsSingle(compiled.Diagnostics);
            Assert.AreEqual("LAB", diagnostic.Id);
            Assert.AreEqual("Property 'MemorySafetyRulesVersion' is not supported by the selected compiler.", diagnostic.Message);
            Assert.AreEqual("/Input.cs", diagnostic.FilePath);
            Assert.AreEqual(2, diagnostic.StartLineNumber);
        }

        var ilText = await compiled.LoadOutputTextAsync("il");
        Assert.Contains("int32* P", ilText);
    }

    [TestMethod]
    [DataRow(RazorToolchain.SourceGenerator)]
    [DataRow(RazorToolchain.InternalApi)]
    public async Task Directives_RazorLangVersion(RazorToolchain toolchain)
    {
        var services = WorkerServices.CreateTest(TestContext);
        var compiler = services.GetRequiredService<CompilerProxy>();

        var old = await compiler.CompileAsync(CreateRazorLangVersionInput(toolchain, "5.0"));
        var oldDiagnostics = await old.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(oldDiagnostics);
        Assert.AreEqual(1, old.NumErrors);
        Assert.Contains("error RZ1017: Unexpected literal following the 'typeparam' directive. Expected 'line break'.", oldDiagnostics);

        foreach (var version in new[] { "6.0", "Preview", "Latest", "Experimental" })
        {
            var compiled = await compiler.CompileAsync(CreateRazorLangVersionInput(toolchain, version));
            var diagnostics = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
            TestContext.WriteLine(diagnostics);
            Assert.AreEqual(string.Empty, diagnostics, version);
            var generated = await compiled.LoadOutputTextAsync("TestComponent.razor", "gcs");
            Assert.Contains("where T : class", generated, version);
        }

        var reset = await compiler.CompileAsync(CreateRazorLangVersionInput(toolchain, "5.0"));
        Assert.AreEqual(1, reset.NumErrors);
        var defaultVersion = await compiler.CompileAsync(CreateRazorLangVersionInput(toolchain, null));
        Assert.AreEqual(string.Empty, await defaultVersion.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType));
        Assert.Contains("where T : class", await defaultVersion.LoadOutputTextAsync("TestComponent.razor", "gcs"));
    }

    [TestMethod]
    [DataRow(RazorToolchain.SourceGenerator)]
    [DataRow(RazorToolchain.InternalApi)]
    public async Task Directives_RazorLangVersion_Invalid(RazorToolchain toolchain)
    {
        var services = WorkerServices.CreateTest(TestContext);
        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(CreateRazorLangVersionInput(toolchain, "invalid"));

        Assert.AreEqual(0, compiled.NumErrors);
        Assert.AreEqual(1, compiled.NumWarnings);
        var diagnostic = Assert.ContainsSingle(compiled.Diagnostics.Where(static d => d.Id == "LAB"));
        Assert.AreEqual("LAB", diagnostic.Id);
        Assert.AreEqual("Invalid property value 'invalid'.", diagnostic.Message);
        Assert.AreEqual("/Options.cs", diagnostic.FilePath);
        Assert.AreEqual(1, diagnostic.StartLineNumber);
    }

    [TestMethod]
    [DataRow(RazorToolchain.SourceGenerator)]
    [DataRow(RazorToolchain.InternalApi)]
    public async Task Directives_RazorLangVersion_OlderCompiler(RazorToolchain toolchain)
    {
        using var httpMessageHandler = new MockHttpMessageHandler(TestContext);
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);
        await services.GetRequiredService<CompilerDependencyProvider>()
            .UseAsync(CompilerKind.Razor, "9.0.0-preview.25128.1", BuildConfiguration.Release);
        var compiler = services.GetRequiredService<CompilerProxy>();

        var compiled = await compiler.CompileAsync(CreateRazorLangVersionInput(toolchain, null));
        var diagnostics = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnostics);
        Assert.AreEqual(string.Empty, diagnostics);
        Assert.Contains("where T : class", await compiled.LoadOutputTextAsync("TestComponent.razor", "gcs"));

        compiled = await compiler.CompileAsync(CreateRazorLangVersionInput(toolchain, "Preview"));
        Assert.AreEqual(0, compiled.NumErrors);
        Assert.AreEqual(1, compiled.NumWarnings);
        var diagnostic = Assert.ContainsSingle(compiled.Diagnostics.Where(static d => d.Id == "LAB"));
        Assert.AreEqual("LAB", diagnostic.Id);
        Assert.AreEqual("Invalid property value 'Preview'.", diagnostic.Message);
    }

    private static CompilationInput CreateRazorLangVersionInput(RazorToolchain toolchain, string? version) => new(new([
        new() { FileName = "Options.cs", Text = version is null ? "" : $"#:property RazorLangVersion={version}" },
        new() { FileName = "TestComponent.razor", Text = "@typeparam T where T : class" },
    ]))
    {
        RazorToolchain = toolchain,
    };

    [TestMethod, CombinatorialData]
    public async Task Directives_TargetFramework(bool fx)
    {
        var services = WorkerServices.CreateTest(TestContext);

        var source = $$"""
            #:property TargetFramework={{(fx ? "net472" : "net9.0")}}
            class C
            {
                string M(string? x)
                {
                    System.Diagnostics.Debug.Assert(x != null);
                    return x;
                }
            }
            """;

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = source }])));

        var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnosticsText);

        // .NET Framework does not have nullable-annotated `Debug.Assert` API.
        if (fx)
        {
            Assert.AreEqual("""
                (7,16): warning CS8603: Possible null reference return.
                            return x;
                """.ReplaceLineEndings(), diagnosticsText);
        }
        else
        {
            Assert.AreEqual(string.Empty, diagnosticsText);
        }
    }

    [TestMethod]
    public async Task BclSourceGenerator_GeneratedRegex()
    {
        var services = WorkerServices.CreateTest(TestContext);

        var source = """
            using System.Text.RegularExpressions;
            using System;

            Console.Write(EmailValidator.IsValid("a@b.co"));

            public static partial class EmailValidator
            {
                [GeneratedRegex(@"^[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}$", RegexOptions.IgnoreCase)]
                private static partial Regex EmailRegex();

                public static bool IsValid(string input) => EmailRegex().IsMatch(input);
            }
            """;

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = source }])));

        var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual(string.Empty, diagnosticsText);

        var cSharpText = await compiled.LoadOutputTextAsync("cs");
        TestContext.WriteLine(cSharpText);
        Assert.Contains("EmailRegex", cSharpText);

        var ilText = await compiled.LoadOutputTextAsync("il");
        TestContext.WriteLine(ilText);
        Assert.Contains("EmailRegex", ilText);

        var runText = await compiled.LoadOutputTextAsync("run");
        TestContext.WriteLine(runText);
        Assert.AreEqual("""
            Exit code: 0
            Stdout:
            True
            Stderr:
            """.ReplaceLineEndings("\n"), runText.Trim());
    }

    [TestMethod]
    public async Task Directives_Package()
    {
        var services = WorkerServices.CreateTest(TestContext);

        var source = """
            #:package Humanizer
            using Humanizer;
            using System;
            Console.Write(DateTimeOffset.Now.Humanize());
            """;

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = source }])));

        var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual(string.Empty, diagnosticsText);

        var runText = await compiled.LoadOutputTextAsync("run");
        TestContext.WriteLine(runText);
        Assert.AreEqual("""
            Exit code: 0
            Stdout:
            now
            Stderr:
            """.ReplaceLineEndings("\n"), runText.Trim());
    }

    [TestMethod]
    public async Task Directives_Package_Unification()
    {
        var services = WorkerServices.CreateTest(TestContext);

        var source = """
            #:package System.Reactive.Providers@3.1.1
            #:package System.Reactive.PlatformServices@3.0.0
            using System;
            using System.Reactive.Linq;
            using System.Reactive.PlatformServices;
            _ = Qbservable.Provider; // System.Reactive.Providers needed
            _ = typeof(CurrentPlatformEnlightenmentProvider); // System.Reactive.PlatformServices needed
            Console.Write(typeof(Observable).Assembly.GetName().Version); // System.Reactive.Linq, version 3.0.3000.0 = 3.1.1
            """;

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = source }])));

        var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual(string.Empty, diagnosticsText);

        var runText = await compiled.LoadOutputTextAsync("run");
        TestContext.WriteLine(runText);
        Assert.AreEqual("""
            Exit code: 0
            Stdout:
            3.0.3000.0
            Stderr:
            """.ReplaceLineEndings("\n"), runText.Trim());
    }

    /// <summary>
    /// In this example, the referenced package references ASP.NET Core v9 but we have v10+.
    /// We should not pass both to the compiler to avoid compiler errors due to duplicate references.
    /// </summary>
    [TestMethod]
    public async Task Directives_Package_DuplicateRefs()
    {
        var services = WorkerServices.CreateTest(TestContext);

        var csSource = """
            #:package Microsoft.FluentUI.AspNetCore.Components@4.12.1
            """;

        var razorSource = """
            @using Microsoft.FluentUI.AspNetCore.Components
            <FluentButton />
            """;

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new(
            [
                new() { FileName = "Input.cs", Text = csSource },
                new() { FileName = "Input.razor", Text = razorSource },
            ])));

        var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual(string.Empty, diagnosticsText);

        var csText = await compiled.LoadOutputTextAsync("cs");
        TestContext.WriteLine(csText);
        Assert.Contains("__builder.OpenComponent<FluentButton>", csText);
    }

    [TestMethod, CombinatorialData]
    public async Task Directives_Package_Suppressor(bool runAnalyzers, bool warningsAsErrors)
    {
        var source = $$"""
            #:property RunAnalyzers={{runAnalyzers}}
            #:package Microsoft.Unity.Analyzers@1.28.0
            public class C
            {
                [UnityEngine.SerializeField] private int serialized;
                public int Read() => serialized;
                public void M() { int unused; }
            }
            namespace UnityEngine
            {
                public sealed class SerializeField : System.Attribute { }
            }
            """;
        using var httpMessageHandler = new MockHttpMessageHandler(TestContext);
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);
        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = source }]))
            {
                Configuration = warningsAsErrors ? """
                    Config.CSharpCompilationOptions(options => options.WithSpecificDiagnosticOptions(
                        options.SpecificDiagnosticOptions.SetItem("CS0649", ReportDiagnostic.Error)));
                    """ : null,
            });

        var diagnostics = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnostics);
        Assert.AreEqual(!runAnalyzers && warningsAsErrors ? 1 : 0, compiled.NumErrors);
        Assert.AreEqual(runAnalyzers || warningsAsErrors ? 1 : 2, compiled.NumWarnings);
        compiled.Diagnostics.Where(d => d.Severity == DiagnosticDataSeverity.Warning)
            .Select(d => d.Id).Should().BeEquivalentTo(runAnalyzers || warningsAsErrors ? ["CS0168"] : new[] { "CS0168", "CS0649" });
        Assert.AreEqual(!runAnalyzers, diagnostics.Contains("CS0649", StringComparison.Ordinal));
        Assert.Contains("Read", await compiled.LoadOutputTextAsync("il"));
    }

    [TestMethod, CombinatorialData]
    public async Task SyntaxTreeWarningsAsErrors_DoNotBlockEmit(bool global)
    {
        using var httpMessageHandler = new MockHttpMessageHandler(TestContext);
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);
        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new(
            [
                new()
                {
                    FileName = "Input.cs",
                    Text = "public class C { public void M() { int unused; } }",
                },
            ]))
            {
                Configuration = $$"""
                    using System.Threading;
                    Config.CSharpCompilationOptions(options => options.WithSyntaxTreeOptionsProvider(new WarningOptions()));

                    public sealed class WarningOptions : SyntaxTreeOptionsProvider
                    {
                        public override GeneratedKind IsGenerated(SyntaxTree tree, CancellationToken cancellationToken)
                            => GeneratedKind.Unknown;
                        public override bool TryGetDiagnosticValue(SyntaxTree tree, string diagnosticId,
                            CancellationToken cancellationToken, out ReportDiagnostic severity)
                        {
                            severity = ReportDiagnostic.Error;
                            return {{(!global).ToString().ToLowerInvariant()}} && diagnosticId == "CS0168";
                        }
                        public override bool TryGetGlobalDiagnosticValue(string diagnosticId,
                            CancellationToken cancellationToken, out ReportDiagnostic severity)
                        {
                            severity = ReportDiagnostic.Error;
                            return {{global.ToString().ToLowerInvariant()}} && diagnosticId == "CS0168";
                        }
                    }
                    """,
            });

        Assert.AreEqual(1, compiled.NumErrors);
        Assert.AreEqual(0, compiled.NumWarnings);
        var diagnostic = Assert.ContainsSingle(compiled.Diagnostics.Where(d => d.Severity == DiagnosticDataSeverity.Error));
        Assert.AreEqual("CS0168", diagnostic.Id);
        Assert.Contains("void M (", await compiled.LoadOutputTextAsync("il"));
    }

    [TestMethod, CombinatorialData]
    public async Task ImplicitWarningsAsErrors_DoNotBlockEmit(bool runAnalyzers)
    {
        var services = WorkerServices.CreateTest(TestContext);
        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new(
            [
                new()
                {
                    FileName = "Input.cs",
                    Text = $$"""
                        #:property RunAnalyzers={{runAnalyzers}}
                        [System.Diagnostics.CodeAnalysis.Experimental("TEST001")]
                        public class C;
                        public class D { public C Read() => null!; }
                        """,
                },
            ])));

        TestContext.WriteLine(await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType));
        Assert.AreEqual(1, compiled.NumErrors);
        Assert.AreEqual(0, compiled.NumWarnings);
        var diagnostic = Assert.ContainsSingle(compiled.Diagnostics.Where(d => d.Severity == DiagnosticDataSeverity.Error));
        Assert.AreEqual("TEST001", diagnostic.Id);
        Assert.Contains("Read", await compiled.LoadOutputTextAsync("il"));
    }

    [TestMethod, CombinatorialData]
    public async Task Diagnostics_HiddenWithCompilerErrors(bool runAnalyzers, bool includeHidden)
    {
        var services = WorkerServices.CreateTest(TestContext);
        var compiled = await services.GetRequiredService<CompilerProxy>().CompileAsync(new(new(
        [
            new()
            {
                FileName = "Input.cs",
                Text = $$"""
                    #:property RunAnalyzers={{runAnalyzers}}
                    using System.Linq;
                    public class C { public void M() => Missing(); }
                    """,
            },
        ]))
        {
            Preferences = CompilationPreferences.Default with { IncludeHiddenDiagnostics = includeHidden },
        });

        Assert.AreEqual(1, compiled.NumErrors);
        Assert.AreEqual(0, compiled.NumWarnings);
        var hidden = compiled.Diagnostics.Should().ContainSingle(d => d.Id == "CS8019").Which;
        Assert.AreEqual(includeHidden ? DiagnosticDataSeverity.Info : DiagnosticDataSeverity.Hint, hidden.Severity);
        var text = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        Assert.AreEqual(includeHidden, text.Contains("CS8019", StringComparison.Ordinal));
        Assert.IsEmpty(await compiled.LoadOutputTextAsync("il"));
    }

    [TestMethod, CombinatorialData]
    public async Task Diagnostics_Analyzers_PreserveEmitErrors(bool warningsAsErrors)
    {
        using var httpMessageHandler = new MockHttpMessageHandler(TestContext);
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);
        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new(
            [
                new()
                {
                    FileName = "Input.cs",
                    Text = """
                        #:property RunAnalyzers=true
                        #:property DebugType=portable
                        public class C;
                        """,
                },
            ]))
            {
                Configuration = $$"""
                    using System.Linq;
                    Config.CSharpCompilationOptions(options => options.WithGeneralDiagnosticOption(
                        ReportDiagnostic.{{(warningsAsErrors ? "Error" : "Default")}}));
                    Config.CSharpCompilation(comp => comp.AddSyntaxTrees(
                        CSharpSyntaxTree.ParseText("public class Added;",
                            options: (CSharpParseOptions)comp.SyntaxTrees.First().Options,
                            path: "/Added.cs")));
                    """,
            });

        TestContext.WriteLine(await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType));
        // error CS8055: Cannot emit debug information for a source text without encoding.
        var diagnostic = Assert.ContainsSingle(compiled.Diagnostics.Where(d => d.Severity == DiagnosticDataSeverity.Error));
        Assert.AreEqual("CS8055", diagnostic.Id);
        Assert.AreEqual("/Added.cs", diagnostic.FilePath);
        Assert.AreEqual(1, compiled.NumErrors);
        Assert.AreEqual(0, compiled.NumWarnings);
    }

    [TestMethod]
    public async Task Directives_Package_Roslyn()
    {
        var services = WorkerServices.CreateTest(TestContext);

        var source = """
            #:package Microsoft.CodeAnalysis@*-*
            #:package Basic.Reference.Assemblies.Net100@*-*

            using System;
            using Microsoft.CodeAnalysis;
            using Microsoft.CodeAnalysis.CSharp;
            using Basic.Reference.Assemblies;

            var compilation = CSharpCompilation.Create(
                "Test",
                [CSharpSyntaxTree.ParseText("class C {")],
                Net100.References.All,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            Console.Write(string.Join("\n", compilation.GetDiagnostics()));
            """;

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = source }])));

        var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual(string.Empty, diagnosticsText);

        var runText = await compiled.LoadOutputTextAsync("run");
        TestContext.WriteLine(runText);
        Assert.AreEqual("""
            Exit code: 0
            Stdout:
            (1,10): error CS1513: } expected
            Stderr:
            """.ReplaceLineEndings("\n"), runText.Trim());
    }

    /// <summary>
    /// When one package does not exist, the other should still be downloaded.
    /// </summary>
    [TestMethod]
    public async Task Directives_Package_OneDoesNotExist()
    {
        var services = WorkerServices.CreateTest(TestContext);

        var source = """
            #:package Humanizer.Core
            #:package Microsoft.CodeAnalysis@1000
            using Humanizer;
            using System;
            Console.Write(DateTimeOffset.Now.Humanize());
            """;

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = source }])));

        var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual("""
            (2,1): warning LAB: Cannot find a version for package 'Microsoft.CodeAnalysis' in range '[1000.0.0, )'.
                #:package Microsoft.CodeAnalysis@1000
            """.ReplaceLineEndings(), diagnosticsText);

        var runText = await compiled.LoadOutputTextAsync("run");
        TestContext.WriteLine(runText);
        Assert.AreEqual("""
            Exit code: 0
            Stdout:
            now
            Stderr:
            """.ReplaceLineEndings("\n"), runText.Trim());
    }

    /// <summary>
    /// Directives should have an effect on IDE too
    /// and <c>OutputType</c> should not be overridden.
    /// </summary>
    [TestMethod]
    public async Task Directives_OutputType_Live()
    {
        var services = WorkerServices.CreateTest(TestContext);

        var source = """
            #:property OutputType=WinMdObj

            partial class C
            {
                public event System.Action E { add { return default; } remove { } }
            }

            namespace System.Runtime.InteropServices.WindowsRuntime
            {
                public struct EventRegistrationToken { }
            }
            """;

        var compiler = services.GetRequiredService<CompilerProxy>();

        var compiled = await compiler.CompileAsync(new(new(
        [
            new() { FileName = "Input.cs", Text = source },
            new() { FileName = "Options.cs", Text = "#:property RunAnalyzers=true" },
        ])));

        var diagnosticsText = await compiled.LoadOutputTextAsync(CompiledAssembly.DiagnosticsOutputType);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual(string.Empty, diagnosticsText);

        var languageServices = await compiler.GetLanguageServicesAsync();
        await languageServices.OnCompilationFinishedAsync();
        await languageServices.OnDidChangeWorkspaceAsync([new("Input.cs", "Input.cs") { NewContent = source }]);

        var markers = await languageServices.GetDiagnosticsAsync("Input.cs");
        markers.Select(m => m.ToDisplayString()).Should().BeEquivalentTo(
        [
            "(3,15): hint IDE0040: Accessibility modifiers required",
            "(5,36): hint IDE0027: Use expression body for accessor",
        ]);
    }

    [TestMethod]
    public async Task FormatCode_01()
    {
        var services = WorkerServices.CreateTest(TestContext);
        var compiler = services.GetRequiredService<CompilerProxy>();

        var unformatted = """
            class Test{
            public void Method(  ){
            var x=1;
            }
            }
            """;

        var formatted = (await compiler.FormatCodeAsync(unformatted, isScript: false))
            .ReplaceLineEndings(Environment.NewLine);

        var expected = """
            class Test
            {
                public void Method()
                {
                    var x = 1;
                }
            }
            """.ReplaceLineEndings(Environment.NewLine);

        Assert.AreEqual(expected, formatted);
    }

    [TestMethod]
    public async Task FormatCode_02()
    {
        var services = WorkerServices.CreateTest(TestContext);
        var compiler = services.GetRequiredService<CompilerProxy>();

        var unformatted = """
              #r   "nuget: Newtonsoft.Json, 13.0.3"
            using   Newtonsoft.Json;
              var   json = "{}"; 
            """;

        var formatted = (await compiler.FormatCodeAsync(unformatted, isScript: true))
            .ReplaceLineEndings(Environment.NewLine);

        var expected = """
            #r "nuget: Newtonsoft.Json, 13.0.3"
            using Newtonsoft.Json;

            var json = "{}";
            """.ReplaceLineEndings(Environment.NewLine);

        Assert.AreEqual(expected, formatted);
    }
}

/// <summary>
/// Records requests and completes them asynchronously like a real network would.
/// </summary>
internal sealed class AsyncRecordingHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
{
    public const string FailureMessage = "Simulated network failure.";

    public ConcurrentQueue<string> RequestedPaths { get; } = new();

    public bool FailRequests { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        RequestedPaths.Enqueue(request.RequestUri!.AbsolutePath);
        await Task.Yield();

        if (FailRequests)
        {
            throw new HttpRequestException(FailureMessage);
        }

        return await base.SendAsync(request, cancellationToken);
    }
}

internal sealed partial class MockHttpMessageHandler : HttpClientHandler
{
    private readonly TestContext testContext;
    private readonly string directory;

    public MockHttpMessageHandler(TestContext testContext)
    {
        this.testContext = testContext;
        directory = Path.GetDirectoryName(GetType().Assembly.Location)!;
    }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (request.RequestUri?.Host != "localhost")
        {
            testContext.WriteLine($"Skipping mocking non-localhost request: {request.RequestUri}");
            return base.SendAsync(request, cancellationToken);
        }

        testContext.WriteLine($"Mocking request: {request.RequestUri}");

        if (UrlRegex.Match(request.RequestUri?.ToString() ?? "") is
            {
                Success: true,
                Groups: [_, { ValueSpan: var fileName }],
            })
        {
            if (fileName.EndsWith(".wasm", StringComparison.Ordinal))
            {
                var assemblyName = fileName[..^5];
                var assemblyPath = Path.Join(directory, assemblyName) + ".dll";

                if (!File.Exists(assemblyPath))
                {
                    // Shared-framework assemblies are not copied to the test output.
                    assemblyPath = Assembly.Load(assemblyName.ToString()).Location;
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(File.OpenRead(assemblyPath)),
                });
            }
        }

        throw new NotImplementedException(request.RequestUri?.ToString());
    }

    [GeneratedRegex("""^https?://localhost/_framework/(.*)$""")]
    private static partial Regex UrlRegex { get; }
}
