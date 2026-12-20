using DotNetLab.Lab;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting.Combinatorial;

namespace DotNetLab;

[TestClass]
public sealed class ExecutorTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    [DataRow("compile")]
    [DataRow("output")]
    [DataRow("none")]
    public async Task CompilationNotification_DoesNotApplyAnotherResult(string replacement)
    {
        var services = WorkerServices.CreateTest(TestContext);
        var compiler = services.GetRequiredService<CompilerProxy>();
        var executor = services.GetRequiredService<WorkerInputMessage.IExecutor>();
        var input = new CompilationInput(new(
        [
            new()
            {
                FileName = "Input.cs",
                Text = "#:property RunAnalyzers=true\n#error original\npublic class C;",
            },
        ]));
        var original = await compiler.CompileAsync(input);
        var languageServices = await compiler.GetLanguageServicesAsync();
        const string uri = "file:///in/test/Input.cs";
        await executor.HandleAsync(new WorkerInputMessage.OnDidChangeWorkspace(
            [new(uri, "Input.cs") { NewContent = input.Inputs.Value[0].Text }], Refresh: false)
            { Id = 1, InputLoadId = 1 });
        await languageServices.OnCompilationFinishedAsync();
        var nextInput = new CompilationInput(new(
        [
            new()
            {
                FileName = "Input.cs",
                Text = "#:property RunAnalyzers=false\n#error replacement\npublic class C;",
            },
        ]));
        if (replacement == "compile")
        {
            await executor.HandleAsync(new WorkerInputMessage.Compile(nextInput, LanguageServicesEnabled: false)
                { Id = 2, InputLoadId = 1 });
        }
        else if (replacement == "output")
        {
            var output = await executor.HandleAsync(new WorkerInputMessage.GetOutput(
                nextInput, File: null, OutputType: CompiledAssembly.DiagnosticsOutputType) { Id = 2 });
            Assert.Contains("replacement", output.Text);
        }

        // Deliver the original notification after a later request has had a chance to replace LastResult.
        await languageServices.OnCompilationFinishedAsync(original);
        Assert.AreSame(original, languageServices.CompilerCache);
        var markers = await languageServices.GetDiagnosticsAsync(uri);
        Assert.Contains("original", Assert.ContainsSingle(markers.Where(m => m.GetCode() == "CS1029")).Message);
    }

    [TestMethod, CombinatorialData]
    public async Task AnalyzerErrors_DoNotBlockRunAndRazorRendering(
        [CombinatorialValues(RazorToolchain.SourceGenerator, RazorToolchain.InternalApi)] RazorToolchain toolchain,
        bool runAnalyzers,
        bool analyzerError)
    {
        using var httpMessageHandler = new MockHttpMessageHandler(TestContext);
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);
        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new(
            [
                new()
                {
                    FileName = "Input.cs",
                    Text = $$"""
                        #:property RunAnalyzers={{runAnalyzers}}
                        #:package Microsoft.CodeAnalysis.BannedApiAnalyzers@5.6.0
                        System.Console.Write("executed");
                        """,
                },
                new() { FileName = "BannedSymbols.txt", Text = "T:System.Console;Not allowed" },
                new() { FileName = "TestComponent.razor", Text = "<div>rendered</div>" },
            ]))
            {
                RazorToolchain = toolchain,
                Configuration = $$"""
                    Config.CSharpCompilationOptions(options => options.WithSpecificDiagnosticOptions(
                        options.SpecificDiagnosticOptions.SetItem("RS0030", ReportDiagnostic.{{(analyzerError ? "Error" : "Warn")}})));
                    """,
            });

        Assert.AreEqual(runAnalyzers && analyzerError ? 1 : 0, compiled.NumErrors);
        Assert.AreEqual(runAnalyzers && !analyzerError ? 1 : 0, compiled.NumWarnings);
        var diagnostics = compiled.GetRequiredGlobalOutput(CompiledAssembly.DiagnosticsOutputType).Text;
        Assert.IsNotNull(diagnostics);
        if (runAnalyzers)
        {
            Assert.Contains(analyzerError ? "error RS0030:" : "warning RS0030:", diagnostics);
        }
        else
        {
            Assert.AreEqual(string.Empty, diagnostics);
        }

        var run = (await compiled.GetRequiredGlobalOutput("run").LoadAsync()).Text;
        var html = (await compiled.GetRequiredOutput("TestComponent.razor", "html").LoadAsync()).Text;
        TestContext.WriteLine(run);
        TestContext.WriteLine(html);
        Assert.AreEqual("""
            Exit code: 0
            Stdout:
            executed
            Stderr:

            """.ReplaceLineEndings("\n"), run);
        Assert.AreEqual("<div>rendered</div>", html);
    }

    [TestMethod, CombinatorialData]
    public async Task WarningsAsErrors_DoNotBlockRunAndRazorRendering(
        [CombinatorialValues(RazorToolchain.SourceGenerator, RazorToolchain.InternalApi)] RazorToolchain toolchain,
        bool specific)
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
                        System.Console.Write("executed");
                        public class C
                        {
                            #pragma warning disable CS0169
                            private int unusedField;
                            public void M() { int unused; }
                        }
                        """,
                },
                new() { FileName = "TestComponent.razor", Text = "<div>rendered</div>" },
            ]))
            {
                RazorToolchain = toolchain,
                Configuration = specific ? """
                    Config.CSharpCompilationOptions(options => options.WithSpecificDiagnosticOptions(
                        options.SpecificDiagnosticOptions.SetItem("CS0168", ReportDiagnostic.Error)));
                    """ : """
                    Config.CSharpCompilationOptions(options => options.WithGeneralDiagnosticOption(ReportDiagnostic.Error));
                    """,
            });

        Assert.AreEqual(1, compiled.NumErrors);
        Assert.AreEqual(0, compiled.NumWarnings);
        var diagnostic = Assert.ContainsSingle(compiled.Diagnostics.Where(d => d.Severity == DiagnosticDataSeverity.Error));
        Assert.AreEqual("CS0168", diagnostic.Id);
        var diagnostics = compiled.GetRequiredGlobalOutput(CompiledAssembly.DiagnosticsOutputType).Text;
        Assert.IsNotNull(diagnostics);
        Assert.Contains("error CS0168:", diagnostics);
        Assert.Contains("void M (", (await compiled.GetRequiredGlobalOutput("il").LoadAsync()).Text);
        Assert.AreEqual("""
            Exit code: 0
            Stdout:
            executed
            Stderr:

            """.ReplaceLineEndings("\n"), (await compiled.GetRequiredGlobalOutput("run").LoadAsync()).Text);
        Assert.AreEqual("<div>rendered</div>", (await compiled.GetRequiredOutput("TestComponent.razor", "html").LoadAsync()).Text);
    }

    [TestMethod, CombinatorialData]
    public async Task CompilerErrors_BlockRunAndRazorRendering(
        [CombinatorialValues(RazorToolchain.SourceGenerator, RazorToolchain.InternalApi)] RazorToolchain toolchain,
        bool includeHidden)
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
                        using System.Linq;
                        System.Console.MissingMethod();
                        public class C { public void M() { int unused; } }
                        """,
                },
                new() { FileName = "TestComponent.razor", Text = "<div>rendered</div>" },
            ]))
            {
                RazorToolchain = toolchain,
                Preferences = CompilationPreferences.Default with { IncludeHiddenDiagnostics = includeHidden },
                Configuration = """
                    Config.CSharpCompilationOptions(options => options.WithGeneralDiagnosticOption(ReportDiagnostic.Error));
                    """,
            });

        Assert.AreEqual(2, compiled.NumErrors);
        Assert.AreEqual(0, compiled.NumWarnings);
        Assert.Contains("CS8019", compiled.Diagnostics.Select(d => d.Id));
        Assert.IsEmpty((await compiled.GetRequiredGlobalOutput("il").LoadAsync()).Text);
        var run = (await compiled.GetRequiredGlobalOutput("run").LoadAsync()).Text;
        var html = (await compiled.GetRequiredOutput("TestComponent.razor", "html").LoadAsync()).Text;
        Assert.Contains("error CS0117:", run);
        Assert.Contains("error CS0117:", html);
        Assert.DoesNotContain("CS8019", run);
        Assert.DoesNotContain("CS8019", html);
    }

    [TestMethod, CombinatorialData]
    public async Task AsyncMain(bool args)
    {
        var services = WorkerServices.CreateTest(TestContext);

        string code = $$"""
            using System;
            using System.Threading.Tasks;
            class Program
            {
                async static Task<int> Main({{(args ? "string[] args" : "")}})
                {
                    Console.Write("Hello.");
                    await Task.Delay(1);
                    return 42;
                }
            }
            """;

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = code }])));

        var diagnosticsText = compiled.GetRequiredGlobalOutput(CompiledAssembly.DiagnosticsOutputType).Text;
        Assert.IsNotNull(diagnosticsText);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual(string.Empty, diagnosticsText);

        var runText = (await compiled.GetRequiredGlobalOutput("run").LoadAsync()).Text;
        TestContext.WriteLine(runText);
        Assert.AreEqual("""
            Exit code: 42
            Stdout:
            Hello.
            Stderr:

            """.ReplaceLineEndings("\n"), runText);
    }

    [TestMethod]
    [DataRow("\"Hello result\"")]
    [DataRow("123")]
    [DataRow("true")]
    [DataRow("null")]
    public async Task ScriptReturnValue_PrintsFormattedValue(string value)
    {
        var services = WorkerServices.CreateTest(TestContext);

        string code = $"""
            return {value};
            """;

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.csx", Text = code }])));

        var diagnosticsText = compiled.GetRequiredGlobalOutput(CompiledAssembly.DiagnosticsOutputType).Text;
        Assert.IsNotNull(diagnosticsText);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual(string.Empty, diagnosticsText);

        var runText = (await compiled.GetRequiredGlobalOutput("run").LoadAsync()).Text;
        TestContext.WriteLine(runText);
        Assert.AreEqual(string.Format("""
            Exit code: 0
            Stdout:
            {0}
            Stderr:

            """.ReplaceLineEndings("\n"), $"""
            {value}

            """.ReplaceLineEndings()), runText);
    }

    [TestMethod, CombinatorialData]
    public async Task AsyncMain_TopLevel(bool script)
    {
        var services = WorkerServices.CreateTest(TestContext);

        string code = /* lang=C# */ """
            using System;
            using System.Threading.Tasks;
            Console.Write("Hello.");
            await Task.Delay(1);
            return 42;
            """;

        string ext = script ? "csx" : "cs";

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = $"Input.{ext}", Text = code }])));

        var diagnosticsText = compiled.GetRequiredGlobalOutput(CompiledAssembly.DiagnosticsOutputType).Text;
        Assert.IsNotNull(diagnosticsText);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual(string.Empty, diagnosticsText);

        var runText = (await compiled.GetRequiredGlobalOutput("run").LoadAsync()).Text;
        TestContext.WriteLine(runText);
        var expectedExitCode = script ? 0 : 42;
        var expectedStdout = script
            ? $"""
                Hello.42

                """.ReplaceLineEndings()
            : "Hello.";
        Assert.AreEqual(string.Format($$"""
            Exit code: {{expectedExitCode}}
            Stdout:
            {0}
            Stderr:

            """.ReplaceLineEndings("\n"), expectedStdout), runText);
    }

    [TestMethod]
    public async Task VisualBasicCompilation_ReportsVisualBasicDiagnostics()
    {
        var services = WorkerServices.CreateTest(TestContext);
        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new(
            [
                new()
                {
                    FileName = "Input.vb",
                    Text = """
                        Public Module Program
                            Public Sub Main()
                                System.Console.WriteLine(missingValue)
                            End Sub
                        End Module
                        """,
                },
            ])));

        Assert.AreEqual(1, compiled.NumErrors);
        Assert.AreEqual("BC30451", Assert.ContainsSingle(compiled.Diagnostics).Id);
        var diagnostics = compiled.GetRequiredGlobalOutput(CompiledAssembly.DiagnosticsOutputType).Text;
        Assert.IsNotNull(diagnostics);
        Assert.Contains("error BC30451:", diagnostics);
        Assert.Contains("missingValue", diagnostics);

        var run = (await compiled.GetRequiredGlobalOutput("run").LoadAsync()).Text;
        Assert.IsNotNull(run);
        Assert.Contains("Cannot execute due to compilation errors:", run);
        Assert.Contains("BC30451", run);
    }

    [TestMethod]
    public async Task VisualBasicCompilation_ExposesTreeIlAndCSharpDecompilation()
    {
        var services = WorkerServices.CreateTest(TestContext);
        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new(
            [
                new()
                {
                    FileName = "Input.vb",
                    Text = """
                        Public Module Program
                            Public Sub Main()
                                System.Console.Write("VB output")
                            End Sub
                        End Module
                        """,
                },
            ])));

        Assert.AreEqual(0, compiled.NumErrors);
        Assert.AreEqual(string.Empty, compiled.GetRequiredGlobalOutput(CompiledAssembly.DiagnosticsOutputType).Text);

        var tree = (await compiled.GetRequiredOutput("Input.vb", "tree").LoadAsync()).Text;
        Assert.IsNotNull(tree);
        Assert.Contains("ModuleBlockSyntax", tree);
        Assert.Contains("Main", tree);

        var il = (await compiled.GetRequiredGlobalOutput("il").LoadAsync()).Text;
        Assert.IsNotNull(il);
        Assert.Contains("Main", il);
        Assert.Contains("VB output", il);

        var decompiled = (await compiled.GetRequiredGlobalOutput("cs").LoadAsync()).Text;
        Assert.IsNotNull(decompiled);
        Assert.Contains("Main", decompiled);
        Assert.Contains("VB output", decompiled);
    }

    [TestMethod]
    public async Task VisualBasicSubMain_RunsAndCapturesStandardOutput()
    {
        var services = WorkerServices.CreateTest(TestContext);
        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new(
            [
                new()
                {
                    FileName = "Input.vb",
                    Text = """
                        Public Module Program
                            Public Sub Main()
                                System.Console.Write("Hello from VB")
                            End Sub
                        End Module
                        """,
                },
            ])));

        Assert.AreEqual(string.Empty, compiled.GetRequiredGlobalOutput(CompiledAssembly.DiagnosticsOutputType).Text);
        var run = (await compiled.GetRequiredGlobalOutput("run").LoadAsync()).Text;
        Assert.AreEqual("""
            Exit code: 0
            Stdout:
            Hello from VB
            Stderr:

            """.ReplaceLineEndings("\n"), run);
    }

    [TestMethod]
    public async Task MixedCSharpAndVisualBasicInputs_AreRejectedExplicitly()
    {
        var services = WorkerServices.CreateTest(TestContext);
        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new(
            [
                new() { FileName = "Input.cs", Text = "public class C { }" },
                new()
                {
                    FileName = "Input.vb",
                    Text = """
                        Public Module Program
                            Public Sub Main()
                            End Sub
                        End Module
                        """,
                },
            ])));

        var failureOutput = compiled.GetRequiredGlobalOutput("fail");
        Assert.AreEqual("fail", failureOutput.Type);
        var failure = failureOutput.Text;
        Assert.IsNotNull(failure);
        Assert.Contains("C#", failure);
        Assert.IsTrue(
            failure.Contains("VB", StringComparison.OrdinalIgnoreCase) ||
            failure.Contains(".vb", StringComparison.OrdinalIgnoreCase) ||
            failure.Contains("Visual Basic", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task VisualBasicCompilation_RejectsCSharpConfiguration()
    {
        using var httpMessageHandler = new MockHttpMessageHandler(TestContext);
        var services = WorkerServices.CreateTest(TestContext, httpMessageHandler);
        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new(
            [
                new()
                {
                    FileName = "Input.vb",
                    Text = """
                        Public Module Program
                            Public Sub Main()
                            End Sub
                        End Module
                        """,
                },
            ]))
            {
                Configuration = "Config.CSharpCompilationOptions(options => options);",
            });

        var failure = compiled.GetRequiredGlobalOutput("fail").Text;
        Assert.IsNotNull(failure);
        Assert.Contains("C# configuration files are not supported", failure);
    }

    [TestMethod]
    public async Task VisualBasicTemplate_IsAvailableFromTemplateMenu()
    {
        var state = WellKnownSlugs.ShorthandToState["vb"];
        var input = Assert.ContainsSingle(state.Inputs);

        Assert.AreEqual("Program.vb", input.FileName);
        Assert.Contains("Console.WriteLine", input.Text);
        Assert.AreEqual("cs", state.SelectedOutputType);

        var services = WorkerServices.CreateTest(TestContext);
        var compiled = await services.GetRequiredService<CompilerProxy>().CompileAsync(new(new(
        [
            input with
            {
                Text = input.Text.Replace(
                    """Console.WriteLine("Hello.")""",
                    """Console.WriteLine(UCase("hello"))""",
                    StringComparison.Ordinal),
            },
        ])));

        Assert.AreEqual(0, compiled.NumErrors);
        var run = (await compiled.GetRequiredGlobalOutput("run").LoadAsync()).Text;
        Assert.IsNotNull(run);
        Assert.AreEqual("""
            Exit code: 0
            Stdout:
            HELLO

            Stderr:

            """.ReplaceLineEndings("\n"), run.ReplaceLineEndings("\n"));
    }

    [TestMethod]
    public async Task CSharpCompilation_RemainsUnchanged()
    {
        var services = WorkerServices.CreateTest(TestContext);
        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new(
            [
                new()
                {
                    FileName = "Input.cs",
                    Text = """
                        using System;
                        public class Program
                        {
                            public static void Main() => Console.Write("C# unchanged");
                        }
                        """,
                },
            ])));

        Assert.AreEqual(0, compiled.NumErrors);
        Assert.AreEqual(string.Empty, compiled.GetRequiredGlobalOutput(CompiledAssembly.DiagnosticsOutputType).Text);

        var tree = (await compiled.GetRequiredOutput("Input.cs", "tree").LoadAsync()).Text;
        Assert.IsNotNull(tree);
        Assert.Contains("CompilationUnitSyntax", tree);

        var il = (await compiled.GetRequiredGlobalOutput("il").LoadAsync()).Text;
        Assert.IsNotNull(il);
        Assert.Contains("Main", il);
        Assert.Contains("C# unchanged", il);

        var decompiled = (await compiled.GetRequiredGlobalOutput("cs").LoadAsync()).Text;
        Assert.IsNotNull(decompiled);
        Assert.Contains("C# unchanged", decompiled);

        var run = (await compiled.GetRequiredGlobalOutput("run").LoadAsync()).Text;
        Assert.AreEqual("""
            Exit code: 0
            Stdout:
            C# unchanged
            Stderr:

            """.ReplaceLineEndings("\n"), run);
    }

    /// <summary>
    /// Simulate a scenario that can happen in the app: the user's code is executing
    /// while the app's code logs some messages (e.g., IDE is logging info about semantic colorization which is happening in parallel).
    /// The app's logs should not be captured into user's code output.
    /// </summary>
    [TestMethod]
    public async Task AsyncCapture_Logging()
    {
        var services = WorkerServices.CreateTest(TestContext, configureServices: static services =>
        {
            services.AddLogging(static builder =>
            {
                // We only really care about this provider which is used by the background worker.
                // The app itself shouldn't be logging anything while user's code is executing.
                builder.AddProvider(new SimpleConsoleLoggerProvider()); 
            });
        });

        var logger = services.GetRequiredService<ILogger<ExecutorTests>>();

        var (stdout, stderr) = await Util.CaptureConsoleOutputAsync(async () =>
        {
            logger.LogError("log");
            Console.Write("console");
        });

        Assert.AreEqual("console", stdout);
        Assert.AreEqual(string.Empty, stderr);
    }

    /// <summary>
    /// <see href="https://github.com/jjonescz/DotNetLab/issues/132"/>
    /// </summary>
    [TestMethod]
    public async Task Culture()
    {
        var services = WorkerServices.CreateTest(TestContext);

        var source = /* lang=C# */ """
            using System;
            using System.Globalization;
            using System.Collections.Generic;

            var amount = 123.45;
            List<CultureInfo> cultures = [CultureInfo.GetCultureInfo("en-US"), CultureInfo.GetCultureInfo("de-DE")];

            foreach (var culture in  cultures)
            {
                CultureInfo.CurrentCulture = culture;
                Console.Write($"{culture}: ");
                Console.Write($"{amount} ");
                Console.Write("{0} ", amount);
            }
            """;

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = source }])));

        var diagnosticsText = compiled.GetRequiredGlobalOutput(CompiledAssembly.DiagnosticsOutputType).Text;
        Assert.IsNotNull(diagnosticsText);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual(string.Empty, diagnosticsText);

        var runText = (await compiled.GetRequiredGlobalOutput("run").LoadAsync()).Text;
        TestContext.WriteLine(runText);
        Assert.AreEqual("""
            Exit code: 0
            Stdout:
            en-US: 123.45 123.45 de-DE: 123,45 123,45 
            Stderr:

            """.ReplaceLineEndings("\n"), runText);
    }

    [TestMethod]
    public async Task Exception_Sync()
    {
        var services = WorkerServices.CreateTest(TestContext);

        var source = /* lang=C# */ """
            using System;

            M();

            static void M()
            {
                throw new Exception("test");
            }
            """;

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = source }])));

        var diagnosticsText = compiled.GetRequiredGlobalOutput(CompiledAssembly.DiagnosticsOutputType).Text;
        Assert.IsNotNull(diagnosticsText);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual(string.Empty, diagnosticsText);

        var runText = (await compiled.GetRequiredGlobalOutput("run").LoadAsync()).Text;
        TestContext.WriteLine(runText);
        Assert.StartsWith(string.Format("""
            Exit code: -532462766
            Stdout:

            Stderr:
            {0}
            """.ReplaceLineEndings("\n"), """
            Unhandled exception. System.Exception: test
               at Program.<<Main>$>g__M|0_0()
               at Program.<Main>$(String[] args)

            """.ReplaceLineEndings()), runText);
    }

    [TestMethod]
    public async Task Exception_Async()
    {
        var services = WorkerServices.CreateTest(TestContext);

        var source = /* lang=C# */ """
            using System;
            using System.Threading.Tasks;

            await M();

            static async Task M()
            {
                throw new Exception("test");
            }
            """;

        var compiled = await services.GetRequiredService<CompilerProxy>()
            .CompileAsync(new(new([new() { FileName = "Input.cs", Text = source }])));

        var diagnosticsText = compiled.GetRequiredGlobalOutput(CompiledAssembly.DiagnosticsOutputType).Text;
        Assert.IsNotNull(diagnosticsText);
        TestContext.WriteLine(diagnosticsText);
        Assert.AreEqual(string.Empty, diagnosticsText);

        var runText = (await compiled.GetRequiredGlobalOutput("run").LoadAsync()).Text;
        TestContext.WriteLine(runText);
        Assert.StartsWith(string.Format("""
            Exit code: -532462766
            Stdout:

            Stderr:
            {0}
            """.ReplaceLineEndings("\n"), """
            Unhandled exception. System.Exception: test
               at Program.<<Main>$>g__M|0_0()
               at Program.<Main>$(String[] args)

            """.ReplaceLineEndings()), runText);
    }
}
