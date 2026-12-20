using ICSharpCode.Decompiler.Util;
using Microsoft.AspNetCore.Mvc.Razor.Extensions;
using Microsoft.AspNetCore.Razor.Language;
using Microsoft.AspNetCore.Razor.Language.Intermediate;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting.Hosting;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Razor;
using Microsoft.CodeAnalysis.Scripting.Hosting;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.NET.Sdk.Razor.SourceGenerators;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;
using VisualBasicCompilation = Microsoft.CodeAnalysis.VisualBasic.VisualBasicCompilation;
using VisualBasicCompilationOptions = Microsoft.CodeAnalysis.VisualBasic.VisualBasicCompilationOptions;
using VisualBasicParseOptions = Microsoft.CodeAnalysis.VisualBasic.VisualBasicParseOptions;
using VisualBasicSyntaxTree = Microsoft.CodeAnalysis.VisualBasic.VisualBasicSyntaxTree;

namespace DotNetLab;

public sealed class Compiler(
    IServiceProvider services,
    ILogger<Compiler> logger,
    ILoggerFactory loggerFactory,
    CompilerConfiguration compilerSelection)
    : ICompiler
{
    private const string ToolchainHelpText = """

        You can try selecting different Razor toolchain in Settings / Advanced.
        """;

    private const string FileBasedProgramFeatureName = "FileBasedProgram";

    public static readonly string ConfigurationGlobalUsings = """
        global using DotNetLab;
        global using Microsoft.CodeAnalysis;
        global using Microsoft.CodeAnalysis.CSharp;
        global using Microsoft.CodeAnalysis.Emit;
        global using System;

        [assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("Microsoft.CodeAnalysis")]
        [assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("Microsoft.CodeAnalysis.CSharp")]
        """;

    private readonly TreeFormatter treeFormatter = new();

    /// <summary>
    /// Reused for incremental source generation.
    /// </summary>
    private GeneratorDriver? generatorDriver;
    private int lastPackageAnalyzerAssembliesCount;

    internal (CompilationInput Input, LiveCompilationResult Output)? LastResult { get; private set; }

    internal CompilerConfiguration CompilerSelection { get; } = compilerSelection;

    internal static ICSharpCode.Decompiler.DecompilerSettings DefaultCSharpDecompilerSettings => field ??= new(ICSharpCode.Decompiler.CSharp.LanguageVersion.CSharp1)
    {
        LoadInMemory = true,
        ArrayInitializers = false,
        AutomaticEvents = false,
        DecimalConstants = false,
        DoWhileStatement = false,
        ExpandParamsArguments = false,
        FixedBuffers = false,
        ForEachStatement = false,
        ForStatement = false,
        LockStatement = false,
        SparseIntegerSwitch = false,
        StringConcat = false,
        SwitchOnReadOnlySpanChar = false,
        SwitchStatementOnString = false,
        UsingStatement = false,
    };

    public void Dispose()
    {
        LastResult?.Output.Dispose();
    }

    public async ValueTask<CompiledAssembly> CompileAsync(
        CompilationInput input,
        ImmutableDictionary<string, PathOrData>? assemblies,
        ImmutableDictionary<string, PathOrData>? builtInAssemblies,
        AssemblyLoadContext alc)
    {
        if (LastResult is { } cached)
        {
            if (input.Equals(cached.Input))
            {
                return cached.Output.CompiledAssembly;
            }
        }

        var result = await CompileNoCacheAsync(input, assemblies, builtInAssemblies, alc);
        LastResult?.Output.Dispose();
        LastResult = (input, result);
        return result.CompiledAssembly;
    }

    public string FormatCode(string code, bool isScript)
    {
        try
        {
            var parseOptions = CreateDefaultParseOptions();
            parseOptions = Config.Instance.ConfigureCSharpParseOptions(parseOptions);
            if (isScript)
            {
                parseOptions = parseOptions.WithKind(SourceCodeKind.Script);
            }

            var syntaxTree = CSharpSyntaxTree.ParseText(code, parseOptions, encoding: Encoding.UTF8);
            var root = syntaxTree.GetRoot();
            var formattedRoot = root.NormalizeWhitespace();
            return formattedRoot.ToFullString();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to format C# code.");
            return code;
        }
    }

    private async ValueTask<LiveCompilationResult> CompileNoCacheAsync(
        CompilationInput compilationInput,
        ImmutableDictionary<string, PathOrData>? assemblies,
        ImmutableDictionary<string, PathOrData>? builtInAssemblies,
        AssemblyLoadContext alc)
    {
        const string projectName = "TestProject";
        const string directory = "/";

        PeFileWithPdbStream? peFile;

        var parseOptions = CreateDefaultParseOptions();
        CSharpCompilationOptions? options = null;
        var emitOptions = new ExtendedEmitOptions(EmitOptions.Default);

        var references = new RefAssemblyList
        {
            Metadata = RefAssemblyMetadata.All,
            Assemblies = RefAssemblies.All,
        };
        AnalyzerReference? analyzerReference = null;
        ImmutableDictionary<string, PathOrData>? compilerAssemblies = null;
        bool runAnalyzers = false;
        var razorLanguageVersion = RazorUtil.DefaultLanguageVersion;

        Config.Instance.Reset();

        if (compilationInput.Inputs.Value.Any(static input => input.FileName.IsVisualBasicFileName()))
        {
            if (getVisualBasicUnsupportedInputError() is { } error)
            {
                peFile = null;
                return getResult(CompiledAssembly.Fail(error), additionalSyntaxTrees: []);
            }

            return await createResultAsync(prepareVisualBasic());
        }

        // Process `#:` directives first, so the C# Configuration code can perform more fine-grained option manipulation on top of that.
        var directiveDiagnosticInputs = await processDirectivesAsync();

        // If we have a configuration, compile and execute it.
        ImmutableArray<Diagnostic> configDiagnostics;
        if (compilationInput.Configuration is { } configuration)
        {
            (bool configExecutionSuccess, configDiagnostics) = await executeConfigurationAsync(configuration);
            if (!configExecutionSuccess)
            {
                string configDiagnosticsText = configDiagnostics.GetDiagnosticsText(
                    roslynTestFormat: compilationInput.Preferences.RoslynTestDiagnosticFormat);
                ImmutableArray<DiagnosticData> failedConfigDiagnosticData = configDiagnostics
                    .Select(toDiagnosticData)
                    .Distinct()
                    .Order()
                    .ToImmutableArray();
                var configResult = new CompiledAssembly(
                    Files: ImmutableSortedDictionary<string, CompiledFile>.Empty,
                    GlobalOutputs:
                    [
                        new()
                        {
                            Type = CompiledAssembly.DiagnosticsOutputType,
                            Label = CompiledAssembly.DiagnosticsOutputLabel,
                            Language = compilationInput.Preferences.RoslynTestDiagnosticFormat
                                ? CompiledAssembly.CSharpLanguageId
                                : CompiledAssembly.DiagnosticsLanguageId,
                            EagerText = configDiagnosticsText,
                        },
                    ],
                    NumWarnings: configDiagnostics.Count(static d => d.Severity == DiagnosticSeverity.Warning),
                    NumErrors: configDiagnostics.Count(static d => d.Severity == DiagnosticSeverity.Error),
                    Diagnostics: failedConfigDiagnosticData,
                    BaseDirectory: directory)
                {
                    ConfigDiagnosticCount = failedConfigDiagnosticData.Length,
                };
                peFile = null;
                return getResult(configResult, additionalSyntaxTrees: []);
            }
        }
        else
        {
            configDiagnostics = [];
        }

        parseOptions = Config.Instance.ConfigureCSharpParseOptions(parseOptions);
        emitOptions = Config.Instance.ConfigureEmitOptions(emitOptions);
        references = Config.Instance.ConfigureReferences(references);
        
        var packageAnalyzerAssemblies = Config.Instance.ConfigureAnalyzers();
        var sdkAnalyzers = SdkAnalyzerAssemblies.All;
        
        // A #:package can ship the same generator as the ref pack, e.g. System.Text.Json.
        // Keep the ref-pack copy so the versions do not conflict.
        var sdkNames = new HashSet<string>(
            sdkAnalyzers.Select(static a => a.Name),
            StringComparer.OrdinalIgnoreCase);
        
        packageAnalyzerAssemblies = packageAnalyzerAssemblies
            .RemoveAll(a => sdkNames.Contains(a.Name));
        
        var analyzerAssemblies = packageAnalyzerAssemblies.AddRange(sdkAnalyzers);
        analyzerReference = AnalyzerLoader.Load(alc, analyzerAssemblies, runAnalyzers, logger, out var analyzerLoadDiagnostics);
        var packageGenerators = analyzerReference.GetGenerators(LanguageNames.CSharp);
        
        if (logger.IsEnabled(LogLevel.Debug) && references.Assemblies != RefAssemblies.All)
        {
            logger.LogDebug("Using references:\n{References}", references.Assemblies
                .Select(r => $"{r.FileName}: {r.Source}")
                .JoinToString("\n", " - ", ""));
        }

        var optionsProvider = new TestAnalyzerConfigOptionsProvider
        {
            GlobalOptions =
            {
                ["build_property.RazorConfiguration"] = "Default",
                ["build_property.RootNamespace"] = "TestNamespace",
                ["build_property.RazorLangVersion"] = ReferenceEquals(razorLanguageVersion, RazorLanguageVersion.Experimental)
                    ? "Experimental"
                    : razorLanguageVersion.ToString(),
                ["build_property.GenerateRazorMetadataSourceChecksumAttributes"] = "false",
            },
        };

        var cSharpSources = new List<(InputCode Input, CSharpSyntaxTree SyntaxTree)>();
        var nonCSharpSources = new List<InputCode>();

        CSharpParseOptions? scriptOptions = null;

        foreach (var input in compilationInput.Inputs.Value)
        {
            if (input.FileName.IsCSharpFileName(out bool script))
            {
                cSharpSources.Add((input, parseCSharpFile(script, input)));
            }
            else
            {
                nonCSharpSources.Add(input);
            }
        }

        var additionalSyntaxTrees = Config.Instance
            .ConfigureAdditionalSources([])
            .EmptyIfDefault()
            .SelectAsArray(source =>
            {
                bool script = source.FileName?.IsCSharpFileName(out bool isScript) == true && isScript;
                return parseCSharpFile(script, source.ToInputCode());
            });

        var outputKind = GetDefaultOutputKind(cSharpSources.Select(s => s.SyntaxTree));

        options = CreateDefaultCompilationOptions(outputKind);

        options = Config.Instance.ConfigureCSharpCompilationOptions(options);

        GeneratorRunResult razorResult = default;
        ImmutableDictionary<string, (RazorCodeDocument Runtime, RazorCodeDocument? DesignTime)>? razorMap = null;

        var effectiveToolchain = compilationInput.RazorToolchain switch
        {
            RazorToolchain.SourceGeneratorOrInternalApi =>
                compilationInput.RazorStrategy == RazorStrategy.DesignTime
                    ? RazorToolchain.InternalApi
                    : RazorToolchain.SourceGenerator,
            var other => other,
        };

        var (finalCompilation, additionalDiagnostics) = effectiveToolchain switch
        {
            RazorToolchain.SourceGenerator => runRazorSourceGenerator(),
            RazorToolchain.InternalApi => runRazorInternalApi(),
            var other => throw new InvalidOperationException($"Invalid Razor toolchain '{other}'."),
        };

        finalCompilation = Config.Instance.ConfigureCSharpCompilation(finalCompilation);

        var analyzers = analyzerReference.GetAnalyzers(LanguageNames.CSharp);
        ImmutableArray<Diagnostic> compilerDiagnostics = [];
        ImmutableArray<Diagnostic> compilerAndAnalyzerDiagnostics = [];
        if (runAnalyzers && !analyzers.IsEmpty)
        {
            compilerDiagnostics = finalCompilation.GetDiagnostics();
            compilerAndAnalyzerDiagnostics = await finalCompilation.WithAnalyzers(analyzers, new AnalyzerOptions(
                nonCSharpSources.SelectAsArray(static input => (AdditionalText)new TestAdditionalText(
                    text: input.Text, encoding: Encoding.UTF8, path: getFilePath(input))),
                optionsProvider)).GetAllDiagnosticsAsync();
        }

        var razorFiles = nonCSharpSources.Select(input =>
        {
            var filePath = getFilePath(input);
            Result<RazorCodeDocument?> codeDocument = new(() => getRazorCodeDocument(filePath, designTime: compilationInput.RazorStrategy == RazorStrategy.DesignTime));

            if (codeDocument.TryGetValue(out var c) && c is null)
            {
                return KeyValuePair.Create(input.FileName, new CompiledFile([]));
            }

            string razorDiagnostics = codeDocument.Map(c => c?.GetRequiredCSharpDocumentSafe(declarationDocument: false).GetDiagnostics().JoinToString(Environment.NewLine) ?? "").Serialize();

            var compiledFile = new CompiledFile([
                new()
                {
                    Type = "syntax",
                    Label = "Syntax",
                    EagerText = codeDocument.Map(d => d?.GetSyntaxTreeSafe().Serialize() ?? "").Serialize(),
                },
                new()
                {
                    Type = "ir",
                    Label = "IR",
                    Language = CompiledAssembly.CSharpLanguageId,
                    EagerText = codeDocument.Map(d => d?.GetDocumentIntermediateNodeSafe().Serialize() ?? "").Serialize(),
                },
                .. string.IsNullOrEmpty(razorDiagnostics)
                    ? default(ReadOnlySpan<CompiledFileOutput>)
                    : [
                        new()
                        {
                            Type = "razorErrors",
                            Label = "Razor Error List",
                            EagerText = razorDiagnostics,
                        },
                    ],
                new()
                {
                    Type = "gcs",
                    Label = "C#",
                    Language = CompiledAssembly.CSharpLanguageId,
                    EagerText = codeDocument.Map(d => d?.GetCSharpDocumentSafe(declarationDocument: compilationInput.Preferences.ShowDeclarationDocument)?.GetGeneratedCode() ?? "").Serialize(),
                },
                new()
                {
                    Type = "html",
                    Label = "HTML",
                    Language = "html",
                    LazyText = () =>
                    {
                        var document = codeDocument.Unwrap()?.GetDocumentIntermediateNodeSafe()
                            ?? throw new InvalidOperationException("No IR available.");

                        if (document.DocumentKind.StartsWith("mvc"))
                        {
                            throw new InvalidOperationException("Rendering Razor Pages (.cshtml) to HTML is currently not supported. Try Razor Components (.razor) instead.");
                        }

                        if (document.FindPrimaryNamespace() is not { } primaryNamespace)
                        {
                            throw new InvalidOperationException("Cannot find primary namespace.");
                        }

                        if (document.FindPrimaryClass() is not { } primaryClass)
                        {
                            throw new InvalidOperationException("Cannot find primary class.");
                        }

                        var ns = primaryNamespace.GetNameSafe();
                        var cls = primaryClass.GetNameSafe();

                        if (string.IsNullOrEmpty(cls))
                        {
                            throw new InvalidOperationException("Primary class name is empty.");
                        }

                        var componentTypeName = string.IsNullOrEmpty(ns) ? cls : $"{ns}.{cls}";

                        ValueTask<string> result = tryGetEmitStreams(finalCompilation, emitOptions.WithoutPdb(), out var emitStreams, out var error)
                            ? new(Executor.RenderComponentToHtmlAsync(emitStreams.Value.PeStream, componentTypeName))
                            : new(error);
                        return result;
                    },
                },
            ]);

            return KeyValuePair.Create(input.FileName, compiledFile);
        });

        return await createResultAsync(new()
        {
            Compilation = finalCompilation,
            LanguageId = CompiledAssembly.CSharpLanguageId,
            Sources = cSharpSources.SelectAsArray(static s => (s.Input, (SyntaxTree)s.SyntaxTree)),
            AdditionalFiles = razorFiles,
            ConfigDiagnostics = configDiagnostics,
            DiagnosticsBeforeEmit = processDirectiveDiagnostics(),
            CompilerDiagnosticsReportedByAnalyzers = compilerDiagnostics,
            DiagnosticsAfterEmit = [.. additionalDiagnostics, .. analyzerLoadDiagnostics, .. compilerAndAnalyzerDiagnostics],
            AdditionalSyntaxTrees = additionalSyntaxTrees,
        });

        LiveCompilationResult getResult(CompiledAssembly result, ImmutableArray<CSharpSyntaxTree> additionalSyntaxTrees)
        {
            Debug.Assert(!additionalSyntaxTrees.IsDefault);

            var dispose = () => 
            {
                peFile?.Dispose();
            };

#pragma warning disable CA2000 // Ownership of the result is transferred to the caller.
            return new LiveCompilationResult(dispose)
            {
                CompiledAssembly = result,
                CompilerAssemblies = compilerAssemblies,
                CSharpParseOptions = Config.Instance.HasParseOptions ? parseOptions : null,
                CSharpCompilationOptions = Config.Instance.HasCompilationOptions ? options : null,
                AdditionalSources = additionalSyntaxTrees,
                ReferenceAssemblies = Config.Instance.HasReferences ? references.Metadata : null,
                AnalyzerReference = analyzerReference,
                RunAnalyzers = runAnalyzers,
            };
#pragma warning restore CA2000
        }

        async ValueTask<LiveCompilationResult> createResultAsync(PreparedCompilation prepared)
        {
            var compilation = prepared.Compilation;

            // This is needed to avoid some blocking `Task.Run(...).Result` calls in Roslyn code paths when emitting PDBs
            // which would require monitor waiting which is unsupported in browser wasm.
            await Task.Yield();

            peFile = getPeFile(compilation, emitOptions, out var emitDiagnostics);

            var nonConfigDiagnostics = prepared.DiagnosticsBeforeEmit
                // Do not reintroduce compiler diagnostics that were removed by suppressors.
                .Concat(emitDiagnostics.Except(prepared.CompilerDiagnosticsReportedByAnalyzers))
                .Concat(prepared.DiagnosticsAfterEmit);
            IEnumerable<Diagnostic> allDiagnostics = prepared.ConfigDiagnostics
                .Concat(nonConfigDiagnostics);
            IEnumerable<Diagnostic> filteredDiagnostics = allDiagnostics.Where(filterDiagnostic);

            string diagnosticsText = filteredDiagnostics.GetDiagnosticsText(
                excludeSingleFileName: compilationInput.Preferences.ExcludeSingleFileNameInDiagnostics,
                roslynTestFormat: compilationInput.Preferences.RoslynTestDiagnosticFormat);
            int numWarnings = filteredDiagnostics.Count(static d => d.Severity == DiagnosticSeverity.Warning);
            int numErrors = filteredDiagnostics.Count(static d => d.Severity == DiagnosticSeverity.Error);

            var configDiagnosticData = prepared.ConfigDiagnostics
                .Select(toDiagnosticData)
                .Distinct()
                .Order();
            var nonConfigDiagnosticData = nonConfigDiagnostics
                .Select(toDiagnosticData)
                .Distinct()
                .Order();
            ImmutableArray<DiagnosticData> diagnosticData = configDiagnosticData
                .Concat(nonConfigDiagnosticData)
                .ToImmutableArray();

            var runOutput = new CompiledFileOutput
            {
                Type = "run",
                Label = "Run",
                LazyText = async () =>
                {
                    string output = tryGetEmitStreams(getExecutableCompilation(compilation), emitOptions.WithoutPdb(), out var emitStreams, out var error)
                        ? await Executor.ExecuteAsync(emitStreams.Value.PeStream, references.Assemblies, FormatScriptReturnValue)
                        : error;
                    return output;
                },
            };
            var diagnosticsOutput = new CompiledFileOutput
            {
                Type = CompiledAssembly.DiagnosticsOutputType,
                Label = CompiledAssembly.DiagnosticsOutputLabel,
                Language = compilationInput.Preferences.RoslynTestDiagnosticFormat
                    ? prepared.LanguageId
                    : CompiledAssembly.DiagnosticsLanguageId,
                EagerText = diagnosticsText,
            };

            var result = new CompiledAssembly(
                BaseDirectory: directory,
                Files: prepared.Sources.Select(source =>
                {
                    var syntaxTree = source.SyntaxTree;
                    var compiledFile = new CompiledFile([
                        new()
                        {
                            Type = "tree",
                            Label = "Tree",
                            Language = CompiledAssembly.OutputLanguageId,
                            LazyTextAndMetadata = () =>
                            {
                                var model = compilation.GetSemanticModel(syntaxTree);
                                var formatted = treeFormatter.Format(model, syntaxTree.GetRoot(), TreeFormatter.Options.Default with
                                {
                                    ShowSymbols = compilationInput.Preferences.ShowSymbolKinds,
                                    ExcludeOperations = !compilationInput.Preferences.ShowOperations,
                                    ExcludeBoundNodes = !compilationInput.Preferences.ShowBoundNodes,
                                });
                                return new((
                                    formatted.Text,
                                    new CompiledFileOutputMetadata
                                    {
                                        SemanticTokens = formatted.SemanticTokens,
                                        InputToOutput = formatted.SourceToTree,
                                        OutputToInput = formatted.TreeToSource,
                                        OutputToOutput = formatted.TreeToTree,
                                    }));
                            },
                        },
                    ]);
                    return KeyValuePair.Create(source.Input.FileName, compiledFile);
                }).Concat(prepared.AdditionalFiles).ToImmutableSortedDictionary(static p => p.Key, static p => p.Value),
                NumWarnings: numWarnings,
                NumErrors: numErrors,
                Diagnostics: diagnosticData,
                GlobalOutputs:
                [
                    new()
                    {
                        Type = "il",
                        Label = "IL",
                        Language = CompiledAssembly.CSharpLanguageId,
                        LazyText = () =>
                        {
                            return new(getIl(peFile));
                        },
                    },
                    new()
                    {
                        Type = "seq",
                        Label = "Sequence points",
                        LazyText = () =>
                        {
#pragma warning disable CA2025 // Do not pass 'IDisposable' instances into unawaited tasks - LiveCompilationResult owns the peFile and it should be disposed only when outputs are no longer needed
                            return new(getSequencePoints(peFile));
#pragma warning restore CA2025
                        },
                    },
                    new()
                    {
                        Type = "cs",
                        Label = "C#",
                        Language = CompiledAssembly.CSharpLanguageId,
                        LazyText = () =>
                        {
#pragma warning disable CA2025 // Do not pass 'IDisposable' instances into unawaited tasks - LiveCompilationResult owns the peFile and it should be disposed only when outputs are no longer needed
                            return new(getCSharpAsync(peFile));
#pragma warning restore CA2025
                        },
                    },
                    getAsmOutput(compilation),
                    .. compilation is CSharpCompilation
                        ? new[] { getXmlDocsOutput(compilation), runOutput, diagnosticsOutput }
                        : [diagnosticsOutput, runOutput],
                ])
            {
                ConfigDiagnosticCount = prepared.ConfigDiagnostics.Length,
            };

            return getResult(result, prepared.AdditionalSyntaxTrees);
        }

        string? getVisualBasicUnsupportedInputError()
        {
            if (compilationInput.Inputs.Value.Any(static input =>
                input.FileName.IsCSharpFileName() || input.FileName.IsRazorFileName()))
            {
                return "Combining Visual Basic with C#, scripts, or Razor files is not supported yet.";
            }

            if (compilationInput.Configuration is not null)
            {
                return "C# configuration files are not supported for Visual Basic compilations yet.";
            }

            return null;
        }

        PreparedCompilation prepareVisualBasic()
        {
            var sources = compilationInput.Inputs.Value
                .Where(static input => input.FileName.IsVisualBasicFileName())
                .SelectAsArray(input => (
                    Input: input,
                    SyntaxTree: (SyntaxTree)VisualBasicSyntaxTree.ParseText(
                        input.Text,
                        VisualBasicParseOptions.Default,
                        path: getFilePath(input),
                        encoding: Encoding.UTF8)));

            return new()
            {
                Compilation = VisualBasicCompilation.Create(
                    projectName,
                    sources.Select(static source => source.SyntaxTree),
                    references.Metadata,
                    new VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary)),
                LanguageId = CompiledAssembly.VisualBasicLanguageId,
                Sources = sources,
            };
        }

        bool filterDiagnostic(Diagnostic d) => compilationInput.Preferences.IncludeHiddenDiagnostics || d.Severity != DiagnosticSeverity.Hidden;

        DiagnosticData toDiagnosticData(Diagnostic d)
        {
            return d.ToDiagnosticData(s => s switch
            {
                DiagnosticDataSeverity.Hint when compilationInput.Preferences.IncludeHiddenDiagnostics => DiagnosticDataSeverity.Info,
                _ => s,
            });
        }

        async ValueTask<(bool Success, ImmutableArray<Diagnostic> Diagnostics)> executeConfigurationAsync(string code)
        {
            var configurationParseOptions = parseOptions.WithFeatures(parseOptions.Features.Where(p => p.Key != FileBasedProgramFeatureName));

            var configCompilation = CSharpCompilation.Create(
                // We need a unique assembly name because the ALC can already contain a previous configuration assembly and that would throw on CoreCLR.
                assemblyName: $"Configuration_{Guid.NewGuid():N}",
                syntaxTrees:
                [
                    CSharpSyntaxTree.ParseText(code, configurationParseOptions, directory + "Configuration.cs", Encoding.UTF8),
                    CSharpSyntaxTree.ParseText(ConfigurationGlobalUsings, configurationParseOptions, directory + "GlobalUsings.cs", Encoding.UTF8),
                ],
                references: getConfigurationReferences(assemblies!),
                options: CreateConfigurationCompilationOptions());

            var emitStreams = getEmitStreams(configCompilation, emitOptions.WithoutPdb(), out var diagnostics);

            if (emitStreams != null)
            {
                compilerAssemblies = assemblies;
            }
            else
            {
                // If compilation fails, it might be because older Roslyn is referenced, re-try with built-in versions.
                var configCompilationWithBuiltInReferences = configCompilation.WithReferences(getConfigurationReferences(builtInAssemblies!));
                emitStreams = getEmitStreams(configCompilationWithBuiltInReferences, emitOptions.WithoutPdb(), out var diagnosticsWithBuiltInReferences);
                if (emitStreams != null)
                {
                    diagnostics = diagnosticsWithBuiltInReferences;
                    compilerAssemblies = builtInAssemblies;
                }
            }

            if (emitStreams == null)
            {
                // Return some compiler assemblies anyway, so language services in the Configuration file keep working.
                compilerAssemblies = assemblies;

                return (false, diagnostics);
            }

            var configAssembly = alc.LoadFromStream(emitStreams.Value.PeStream);

            var entryPoint = configAssembly.EntryPoint
                ?? throw new ArgumentException("No entry point found in the configuration assembly.");

            await Executor.InvokeEntryPointAsync(entryPoint);

            return (true, diagnostics);
        }

        MetadataReference[] getConfigurationReferences(ImmutableDictionary<string, PathOrData> assemblies)
        {
            return [
                ..references.Metadata,
                ..assemblies.Values.Select(MetadataReference.LoadFromBytesOrDisk),
            ];
        }

        CSharpSyntaxTree parseCSharpFile(bool script, InputCode input)
        {
            if (script)
            {
                scriptOptions ??= parseOptions.WithKind(SourceCodeKind.Script);
            }

            var filePath = getFilePath(input);
            var currentParseOptions = script ? scriptOptions : parseOptions;
            var syntaxTree = (CSharpSyntaxTree)CSharpSyntaxTree.ParseText(input.Text, currentParseOptions, filePath, Encoding.UTF8);
            return syntaxTree;
        }

        static string getFilePath(InputCode input) => directory + input.FileName;

        (CSharpCompilation FinalCompilation, ImmutableArray<Diagnostic> AdditionalDiagnostics) runRazorSourceGenerator()
        {
            var additionalTextsBuilder = ImmutableArray.CreateBuilder<AdditionalText>();

            foreach (var input in nonCSharpSources)
            {
                var filePath = getFilePath(input);
                additionalTextsBuilder.Add(new TestAdditionalText(text: input.Text, encoding: Encoding.UTF8, path: filePath));
                optionsProvider.AdditionalTextOptions[filePath] = new TestAnalyzerConfigOptions
                {
                    ["build_metadata.AdditionalFiles.TargetPath"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(input.FileName)),
                };

                // If this Razor file has a corresponding CSS file, enable scoping (CSS isolation).
                if (input.FileName.IsRazorFileName())
                {
                    string cssFileName = input.FileName + ".css";
                    if (nonCSharpSources.Any(c => c.FileName.Equals(cssFileName, StringComparison.OrdinalIgnoreCase)))
                    {
                        optionsProvider.AdditionalTextOptions[filePath]["build_metadata.AdditionalFiles.CssScope"] =
                            RazorUtil.GenerateScope(projectName, filePath);
                    }
                }
            }

            var initialCompilation = CSharpCompilation.Create(
                assemblyName: projectName,
                syntaxTrees: cSharpSources
                    .Select(static s => s.SyntaxTree)
                    .Concat(additionalSyntaxTrees),
                references: references.Metadata,
                options: options);

            ISourceGenerator[] generators =
            [
                new RazorSourceGenerator().AsSourceGenerator(),
                .. packageGenerators,
            ];

            if (generatorDriver is null || 
                packageAnalyzerAssemblies.Length > 0 ||
                lastPackageAnalyzerAssembliesCount > 0)
            {
                generatorDriver = CSharpGeneratorDriver.Create(
                    generators: generators,
                    additionalTexts: additionalTextsBuilder.ToImmutable(),
                    parseOptions: parseOptions,
                    optionsProvider: optionsProvider);
            }
            else
            {
                generatorDriver = generatorDriver
                    .ReplaceAdditionalTexts(additionalTextsBuilder.ToImmutable())
                    .WithUpdatedParseOptions(parseOptions)
                    .WithUpdatedAnalyzerConfigOptions(optionsProvider);
            }

            lastPackageAnalyzerAssembliesCount = packageAnalyzerAssemblies.Length;

            generatorDriver = (CSharpGeneratorDriver)generatorDriver.RunGeneratorsAndUpdateCompilation(
                initialCompilation,
                out var finalCommonCompilation,
                out var generatorDiagnostics);

            razorResult = generatorDriver.GetRunResult().Results.FirstOrDefault();

            var finalCompilation = (CSharpCompilation)finalCommonCompilation;

            return (finalCompilation, generatorDiagnostics);
        }

        (CSharpCompilation FinalCompilation, ImmutableArray<Diagnostic> AdditionalDiagnostics) runRazorInternalApi()
        {
            var fileSystem = new VirtualRazorProjectFileSystemProxy();
            foreach (var input in nonCSharpSources)
            {
                if (input.FileName.IsRazorFileName())
                {
                    var filePath = getFilePath(input);
                    var item = RazorAccessors.CreateSourceGeneratorProjectItem(
                        basePath: "/",
                        filePath: filePath,
                        relativePhysicalPath: input.FileName,
                        additionalText: new TestAdditionalText(input.Text, encoding: Encoding.UTF8, path: filePath),
                        cssScope: null);
                    fileSystem.Add(item);
                }
            }

            var cSharpSyntaxTrees = cSharpSources
                .Select(static s => s.SyntaxTree)
                .Concat(additionalSyntaxTrees);

            var config = RazorConfiguration.Default.WithLanguageVersionSafe(razorLanguageVersion);

            // Phase 1: Declaration only (to be used as a reference from which tag helpers will be discovered).
            RazorProjectEngine declarationProjectEngine = createProjectEngine([]);
            var declarationCompilation = CSharpCompilation.Create("TestAssembly",
                syntaxTrees: [
                    .. fileSystem.Inner.EnumerateItemsSafe("/").Select((item) =>
                    {
                        RazorCodeDocument declarationCodeDocument = declarationProjectEngine.ProcessDeclarationOnlySafe(item);
                        // Declaration-only processing produces a single document, not a separate declaration half.
                        string declarationCSharp = declarationCodeDocument.GetRequiredCSharpDocumentSafe(declarationDocument: false).GetGeneratedCode();
                        return CSharpSyntaxTree.ParseText(declarationCSharp, parseOptions, encoding: Encoding.UTF8);
                    }),
                    .. cSharpSyntaxTrees,
                ],
                references.Metadata,
                options);

            // Phase 2: Full generation.
            var projectEngine = createProjectEngine([
                .. references.Metadata,
                declarationCompilation.ToMetadataReference()
            ]);
            var allRazorDiagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
            razorMap = fileSystem.Inner.EnumerateItemsSafe("/")
                .ToImmutableDictionary(
                    keySelector: static (item) => item.FilePath,
                    elementSelector: (item) =>
                    {
                        RazorCodeDocument codeDocument = projectEngine.ProcessSafe(item);
                        RazorCodeDocument? designTimeDocument = projectEngine.ProcessDesignTimeSafe(item);

                        allRazorDiagnostics.AddRange(codeDocument.GetRequiredCSharpDocumentSafe(declarationDocument: false).GetDiagnostics().Select(RazorUtil.ToDiagnostic));

                        return (codeDocument, designTimeDocument);
                    });

            var finalCompilation = CSharpCompilation.Create("TestAssembly",
                [
                    .. razorMap.Values.Select((docs) =>
                    {
                        var cSharpText = docs.Runtime.GetRequiredCSharpDocumentSafe(declarationDocument: false).GetGeneratedCode();
                        return CSharpSyntaxTree.ParseText(cSharpText, parseOptions, encoding: Encoding.UTF8);
                    }),
                    .. cSharpSyntaxTrees,
                ],
                references.Metadata,
                options);

            return (finalCompilation, allRazorDiagnostics.ToImmutable());

            RazorProjectEngine createProjectEngine(IReadOnlyList<MetadataReference> references)
            {
                return RazorProjectEngine.Create(config, fileSystem.Inner, b =>
                {
                    b.SetRootNamespace("TestNamespace");

                    if (RazorUtil.TryCreateDefaultTypeNameFeature(out var defaultTypeNameFeature))
                    {
                        b.Features.Add(defaultTypeNameFeature);
                    }

                    b.Features.Add(new CompilationTagHelperFeature());
                    b.Features.Add(new DefaultMetadataReferenceFeature
                    {
                        References = references,
                    });

                    b.ConfigureRazorParserOptionsSafe(options =>
                    {
                        if (options.GetType().GetProperty("UseRoslynTokenizer") is { } useRoslynTokenizerProperty)
                        {
                            var useRoslynTokenizer = parseOptions.Features.TryGetValue("use-roslyn-tokenizer", out var useRoslynTokenizerValue) &&
                                string.Equals(useRoslynTokenizerValue, bool.TrueString, StringComparison.OrdinalIgnoreCase);
                            useRoslynTokenizerProperty.SetValue(options, useRoslynTokenizer);
                        }

                        if (options.GetType().GetProperty("CSharpParseOptions") is { } cSharpParseOptionsProperty)
                        {
                            cSharpParseOptionsProperty.SetValue(options, parseOptions);
                        }
                    });

                    CompilerFeatures.Register(b);
                    RazorExtensions.Register(b);

                    b.SetCSharpLanguageVersionSafe(LanguageVersion.Preview);
                });
            }
        }

        RazorCodeDocument? getRazorCodeDocument(string filePath, bool designTime)
        {
            return effectiveToolchain switch
            {
                RazorToolchain.SourceGenerator => designTime
                    ? throw new NotSupportedException("Cannot use source generator to obtain design-time internals." + ToolchainHelpText)
                    : getSourceGeneratorRazorCodeDocument(filePath),
                RazorToolchain.InternalApi => getInternalApiRazorCodeDocument(filePath, designTime),
                _ => throw new InvalidOperationException($"Invalid effective Razor toolchain '{compilationInput.RazorToolchain}'."),
            };
        }

        RazorCodeDocument? getSourceGeneratorRazorCodeDocument(string filePath)
        {
            if (razorResult.TryGetHostOutputSafe("RazorGeneratorResult", out var hostOutput) &&
                hostOutput is not null)
            {
                if (new RazorGeneratorResultSafe(hostOutput).TryGetCodeDocument(filePath, out var codeDocument))
                {
                    return codeDocument;
                }

                return null;
            }

            throw new NotSupportedException("The selected version of Razor source generator does not support obtaining information about Razor internals." + ToolchainHelpText);
        }

        RazorCodeDocument? getInternalApiRazorCodeDocument(string filePath, bool designTime)
        {
            if (razorMap != null && razorMap.TryGetValue(filePath, out var docs))
            {
                return designTime ? docs.DesignTime : docs.Runtime;
            }

            return null;
        }

        static Compilation getExecutableCompilation(Compilation compilation)
        {
            return compilation.Options.OutputKind == OutputKind.ConsoleApplication
                ? compilation
                : compilation.WithOptions(compilation.Options.WithOutputKind(OutputKind.ConsoleApplication));
        }

        static (MemoryStream PeStream, MemoryStream? PdbStream)? getEmitStreams(
            Compilation compilation,
            ExtendedEmitOptions emitOptions,
            out ImmutableArray<Diagnostic> diagnostics)
        {
            var options = compilation.Options;
            var specificDiagnosticOptions = options.SpecificDiagnosticOptions;
            foreach (var (id, severity) in specificDiagnosticOptions)
            {
                if (severity == ReportDiagnostic.Error)
                {
                    specificDiagnosticOptions = specificDiagnosticOptions.SetItem(id, ReportDiagnostic.Warn);
                }
            }

            // Some compiler warnings are promoted even without explicit warning-as-error options.
            var originalDiagnostics = compilation.GetDiagnostics();
            foreach (var diagnostic in originalDiagnostics)
            {
                if (diagnostic.IsWarningAsError)
                {
                    specificDiagnosticOptions = specificDiagnosticOptions.SetItem(diagnostic.Id, ReportDiagnostic.Warn);
                }
            }

            var emissionOptions = options
                .WithGeneralDiagnosticOption(options.GeneralDiagnosticOption == ReportDiagnostic.Error
                    ? ReportDiagnostic.Default : options.GeneralDiagnosticOption)
                .WithSpecificDiagnosticOptions(specificDiagnosticOptions);
            if (options.SyntaxTreeOptionsProvider is { } syntaxTreeOptions)
            {
                emissionOptions = emissionOptions.WithSyntaxTreeOptionsProvider(new EmissionSyntaxTreeOptionsProvider(syntaxTreeOptions));
            }
            var emissionCompilation = emissionOptions.Equals(options)
                ? compilation : compilation.WithOptions(emissionOptions);

            var peStream = new MemoryStream();
            var pdbStream = emitOptions.CreatePdbStream ? new MemoryStream() : null;

            IEnumerable<EmbeddedText>? embeddedTexts = emitOptions.EmbedTexts
                ? compilation.SyntaxTrees.Select(static t => EmbeddedText.FromSource(t.FilePath, t.GetText()))
                : null;

            var emitResult = emissionCompilation.Emit(
                peStream,
                pdbStream,
                options: emitOptions.EmitOptions,
                embeddedTexts: embeddedTexts);

            // Emit can omit compiler diagnostics on failure, so append original diagnostics too.
            // When deduplicating, compare within each compilation because diagnostic arguments can contain symbols belonging to that compilation.
            diagnostics = [
                .. originalDiagnostics,
                .. emitResult.Diagnostics.
                    Except(ReferenceEquals(emissionCompilation, compilation)
                        ? originalDiagnostics
                        : emissionCompilation.GetDiagnostics())
                    .Select(diagnostic => compilation is CSharpCompilation cSharpCompilation
                        ? cSharpCompilation.Options.FilterDiagnosticInternal(diagnostic)
                        : diagnostic)
                    .OfType<Diagnostic>(),
            ];

            if (!emitResult.Success)
            {
                return null;
            }

            peStream.Position = 0;
            pdbStream?.Position = 0;
            return (peStream, pdbStream);
        }

        static bool tryGetEmitStreams(
            Compilation compilation,
            ExtendedEmitOptions emitOptions,
            [NotNullWhen(returnValue: true)] out (MemoryStream PeStream, MemoryStream? PdbStream)? emitStreams,
            [NotNullWhen(returnValue: false)] out string? error)
        {
            emitStreams = getEmitStreams(compilation, emitOptions, out var diagnostics);
            if (emitStreams is null)
            {
                error = "Cannot execute due to compilation errors:" + Environment.NewLine +
                    diagnostics.Where(static d => d.Severity != DiagnosticSeverity.Hidden).JoinToString(Environment.NewLine);
                return false;
            }

            error = null;
            return true;
        }

        static PeFileWithPdbStream? getPeFile(
            Compilation compilation,
            ExtendedEmitOptions emitOptions,
            out ImmutableArray<Diagnostic> diagnostics)
        {
            try
            {
#pragma warning disable CA2000 // Dispose objects before losing scope - ownership transferred to PeFileWithPdbStream
                return getEmitStreams(compilation, emitOptions, out diagnostics) is { } emitStreams
                    ? new(exception: null, new(compilation.AssemblyName ?? "", emitStreams.PeStream), emitStreams.PdbStream)
                    : null;
#pragma warning restore CA2000
            }
            catch (Exception ex)
            {
                diagnostics = [];
                return new PeFileWithPdbStream(ExceptionDispatchInfo.Capture(ex), null, null);
            }
        }

        string getIl(PeFileWithPdbStream? peFile)
        {
            if (peFile is null)
            {
                return "";
            }

            var output = new ICSharpCode.Decompiler.PlainTextOutput() { IndentationString = "    " };
            var disassembler = new ICSharpCode.Decompiler.Disassembler.ReflectionDisassembler(output, cancellationToken: default)
            {
                AssemblyResolver = getAssemblyResolver(),
                DecodeCustomAttributeBlobs = compilationInput.Preferences.DecodeCustomAttributeBlobs,
                ShowSequencePoints = compilationInput.Preferences.ShowSequencePoints,
                DebugInfo = peFile.PdbStream != null
                    ? new DebugInfoProvider(loggerFactory.CreateLogger<DebugInfoProvider>(), peFile.PdbStream)
                    : null,
            };

            if (compilationInput.Preferences.FullIl)
            {
                disassembler.WriteAssemblyHeader(peFile.PeFile);
                output.WriteLine();
            }

            disassembler.WriteModuleContents(peFile.PeFile);

            if (compilationInput.Preferences.FullIl)
            {
                output.Write("// references");
                output.WriteLine();
                disassembler.WriteAssemblyReferences(peFile.PeFile.Metadata);
            }

            return output.ToString();
        }

        // Inspired by https://github.com/icsharpcode/ILSpy/pull/1040.
        async Task<string> getSequencePoints(PeFileWithPdbStream? peFile)
        {
            if (peFile is null)
            {
                return "";
            }

            var typeSystem = await getCSharpDecompilerTypeSystemAsync(peFile.PeFile);
            var settings = DefaultCSharpDecompilerSettings;
            var decompiler = new ICSharpCode.Decompiler.CSharp.CSharpDecompiler(typeSystem, settings);

            var output = new StringWriter();
            ICSharpCode.Decompiler.CSharp.OutputVisitor.TokenWriter tokenWriter = new ICSharpCode.Decompiler.CSharp.OutputVisitor.TextWriterTokenWriter(output);
            tokenWriter = ICSharpCode.Decompiler.CSharp.OutputVisitor.TokenWriter.WrapInWriterThatSetsLocationsInAST(tokenWriter);

            var syntaxTree = decompiler.DecompileWholeModuleAsSingleFile();
            syntaxTree.AcceptVisitor(new ICSharpCode.Decompiler.CSharp.OutputVisitor.InsertParenthesesVisitor { InsertParenthesesForReadability = true });
            syntaxTree.AcceptVisitor(new ICSharpCode.Decompiler.CSharp.OutputVisitor.CSharpOutputVisitor(tokenWriter, settings.CSharpFormattingOptions));

            using var sequencePoints = decompiler.CreateSequencePoints(syntaxTree)
                .SelectMany(p => p.Value.Select(s => (Function: p.Key, SequencePoint: s)))
                .GetEnumerator();

            var lineIndex = -1;
            var lines = output.ToString().AsSpan().EnumerateLines().GetEnumerator();

            var result = new StringBuilder();

            while (true)
            {
                if (!sequencePoints.MoveNext())
                {
                    break;
                }

                var (function, sp) = sequencePoints.Current;

                if (sp.IsHidden)
                {
                    continue;
                }

                // Find the corresponding line.
                var targetLineIndex = sp.StartLine - 1;
                while (lineIndex < targetLineIndex && lines.MoveNext())
                {
                    lineIndex++;
                }

                if (lineIndex < 0 || lineIndex != targetLineIndex)
                {
                    break;
                }

                var line = lines.Current;
                var text = line[(sp.StartColumn - 1)..(sp.EndColumn - 1)];
                result.AppendLine($"{function.Name}(IL_{sp.Offset:x4}-IL_{sp.EndOffset:x4} {sp.StartLine}:{sp.StartColumn}-{sp.EndLine}:{sp.EndColumn}): {text}");
            }

            return result.ToString();
        }

        async Task<string> getCSharpAsync(PeFileWithPdbStream? peFile)
        {
            if (peFile is null)
            {
                return "";
            }

            var decompiler = await getCSharpDecompilerAsync(peFile.PeFile);
            return decompiler.DecompileWholeModuleAsString();
        }

        async Task<ICSharpCode.Decompiler.CSharp.CSharpDecompiler> getCSharpDecompilerAsync(ICSharpCode.Decompiler.Metadata.PEFile peFile)
        {
            return new ICSharpCode.Decompiler.CSharp.CSharpDecompiler(
                await getCSharpDecompilerTypeSystemAsync(peFile),
                DefaultCSharpDecompilerSettings);
        }

        async Task<ICSharpCode.Decompiler.TypeSystem.DecompilerTypeSystem> getCSharpDecompilerTypeSystemAsync(ICSharpCode.Decompiler.Metadata.PEFile peFile)
        {
            return await ICSharpCode.Decompiler.TypeSystem.DecompilerTypeSystem.CreateAsync(
                peFile,
                getAssemblyResolver(),
                DefaultCSharpDecompilerSettings);
        }

        ICSharpCode.Decompiler.Metadata.IAssemblyResolver getAssemblyResolver()
        {
            return new DecompilerAssemblyResolver(loggerFactory.CreateLogger<DecompilerAssemblyResolver>(), references.Assemblies);
        }

        CompiledFileOutput getAsmOutput(Compilation compilation)
        {
            var disassembler = services.GetService<IJitAsmDisassembler>();

            if (disassembler == null)
            {
                return new()
                {
                    Type = "asm",
                    Label = "Asm",
                    EagerText = "JIT disassembler is not available.",
                    Metadata = CompiledFileOutputMetadata.JitAsmUnavailableMessage,
                };
            }

            return new()
            {
                Type = "asm",
                Label = "Asm",
                Language = "x86",
                LazyText = () =>
                {
                    string output = tryGetEmitStreams(compilation, emitOptions.WithoutPdb(), out var emitStreams, out var error)
                        ? disassembler.Disassemble(emitStreams.Value.PeStream, references.Assemblies)
                        : error;
                    return new(output);
                },
            };
        }

        static CompiledFileOutput getXmlDocsOutput(Compilation compilation)
        {
            return new()
            {
                Type = "xml",
                Label = "Docs",
                Language = "xml",
                LazyText = () =>
                {
                    using var stream = new MemoryStream();
                    compilation.GenerateDocumentationCommentsInternal(
                        stream,
                        outputNameOverride: null,
                        diagnostics: out _,
                        cancellationToken: default);
                    stream.Position = 0;
                    using var reader = new StreamReader(stream);
                    return new(reader.ReadToEnd());
                },
            };
        }

        async ValueTask<MultiDictionary<InputCode, (TextSpan, string)>?> processDirectivesAsync()
        {
            try
            {
                var diagnostics = new MultiDictionary<InputCode, (TextSpan, string)>();

                var inputs = compilationInput.Inputs.Value
                    .Where(input => input.FileName.IsCSharpFileName(out _));

                var directives = FileLevelDirectiveParser.Instance.Parse(inputs);

                var context = new FileLevelDirective.ConsumerContext
                {
                    Directives = directives,
                    Services = services,
                    Config = Config.Instance,
                };

                await context.ConsumeAsync();
                razorLanguageVersion = context.RazorLanguageVersion ?? razorLanguageVersion;
                runAnalyzers = context.RunAnalyzers;

                foreach (var directive in directives)
                {
                    foreach (var error in directive.Info.Errors)
                    {
                        diagnostics.Add(directive.Info.Input, (directive.Info.Span, error));
                    }
                }

                return diagnostics;
            }
            catch (Exception ex) when (ex is MissingMethodException or TypeLoadException)
            {
                // FileLevelDirectiveParser uses APIs which might not be available in old Roslyn versions.
                // The whole compilation should not crash because of that.
                logger.LogError(ex, "Cannot process file-level directives.");
                return null;
            }
        }

        ImmutableArray<Diagnostic> processDirectiveDiagnostics()
        {
            if (directiveDiagnosticInputs is null)
            {
                return [];
            }

            var builder = ImmutableArray.CreateBuilder<Diagnostic>();

            foreach (var (input, tree) in cSharpSources)
            {
                foreach (var (span, error) in directiveDiagnosticInputs[input])
                {
                    builder.Add(Diagnostic.Create(
                        id: "LAB",
                        category: "FileLevelDirective",
                        message: error,
                        DiagnosticSeverity.Warning,
                        DiagnosticSeverity.Warning,
                        isEnabledByDefault: true,
                        warningLevel: 1,
                        location: Location.Create(tree, span)));
                }
            }

            return builder.ToImmutable();
        }
    }

    public static CSharpParseOptions CreateDefaultParseOptions()
    {
        // IMPORTANT: Keep in sync with `InitialCode.Configuration`.
        return new CSharpParseOptions(LanguageVersion.Preview)
            .WithPreprocessorSymbols("DEBUG")
            .WithFeatures(
            [
                new("use-roslyn-tokenizer", "true"),
                new(FileBasedProgramFeatureName, "true"),
            ]);
    }

    public static OutputKind GetDefaultOutputKind(IEnumerable<SyntaxTree> sources)
    {
        // Choose output kind EXE if there are top-level statements, otherwise DLL.
        // Only do this if parseOptions haven't been changed
        return sources.Any(static s => s.GetRoot().ChildNodes().OfType<GlobalStatementSyntax>().Any())
            ? OutputKind.ConsoleApplication
            : OutputKind.DynamicallyLinkedLibrary;
    }

    public static CSharpCompilationOptions CreateDefaultCompilationOptions(OutputKind outputKind)
    {
        // IMPORTANT: Keep in sync with `InitialCode.Configuration`.
        // (This doesn't mean that we need all the options in both places, since the Config code overrides the defaults.
        // We want just the common options in the Config code so users can change them quickly without much typing.
        // But when we do specify some of these options in the Config code, they should match to avoid confusion).
        return new CSharpCompilationOptions(
            outputKind,
            allowUnsafe: true,
            nullableContextOptions: NullableContextOptions.Enable,
            concurrentBuild: false,
            warningLevel: 9999,
            specificDiagnosticOptions:
            [
                new("CS1701", ReportDiagnostic.Suppress),
                new("CS1702", ReportDiagnostic.Suppress),
            ]);
    }

    public static CSharpCompilationOptions CreateConfigurationCompilationOptions()
    {
        return CreateDefaultCompilationOptions(OutputKind.ConsoleApplication)
            .WithMetadataImportOptions(MetadataImportOptions.Internal)
            .WithIgnoreAccessibility()
            .WithSpecificDiagnosticOptions(
            [
                // warning CS1701: Assuming assembly reference 'System.Runtime, Version=9.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a' used by 'Microsoft.CodeAnalysis.CSharp' matches identity 'System.Runtime, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a' of 'System.Runtime', you may need to supply runtime policy
                KeyValuePair.Create("CS1701", ReportDiagnostic.Suppress),
            ]);
    }

    private sealed class PreparedCompilation
    {
        public required Compilation Compilation { get; init; }
        public required string LanguageId { get; init; }
        public required ImmutableArray<(InputCode Input, SyntaxTree SyntaxTree)> Sources { get; init; }

        public IEnumerable<KeyValuePair<string, CompiledFile>> AdditionalFiles { get; init; } = [];
        public ImmutableArray<Diagnostic> ConfigDiagnostics { get; init; } = [];
        public ImmutableArray<Diagnostic> DiagnosticsBeforeEmit { get; init; } = [];

        // Exclude these from emission diagnostics so suppressors remain effective.
        public ImmutableArray<Diagnostic> CompilerDiagnosticsReportedByAnalyzers { get; init; } = [];
        public ImmutableArray<Diagnostic> DiagnosticsAfterEmit { get; init; } = [];
        public ImmutableArray<CSharpSyntaxTree> AdditionalSyntaxTrees { get; init; } = [];
    }

    private sealed class EmissionSyntaxTreeOptionsProvider(SyntaxTreeOptionsProvider inner) : SyntaxTreeOptionsProvider
    {
        public override GeneratedKind IsGenerated(SyntaxTree tree, CancellationToken cancellationToken)
            => inner.IsGenerated(tree, cancellationToken);

        public override bool TryGetDiagnosticValue(SyntaxTree tree, string diagnosticId,
            CancellationToken cancellationToken, out ReportDiagnostic severity)
        {
            var found = inner.TryGetDiagnosticValue(tree, diagnosticId, cancellationToken, out severity);
            if (severity == ReportDiagnostic.Error)
            {
                severity = ReportDiagnostic.Warn;
            }
            return found;
        }

        public override bool TryGetGlobalDiagnosticValue(string diagnosticId,
            CancellationToken cancellationToken, out ReportDiagnostic severity)
        {
            var found = inner.TryGetGlobalDiagnosticValue(diagnosticId, cancellationToken, out severity);
            if (severity == ReportDiagnostic.Error)
            {
                severity = ReportDiagnostic.Warn;
            }
            return found;
        }
    }

    private static string FormatScriptReturnValue(object? value)
    {
        return CSharpObjectFormatter.Instance.FormatObject(value, new PrintOptions());
    }
}

internal sealed class DecompilerAssemblyResolver(ILogger<DecompilerAssemblyResolver> logger, ImmutableArray<RefAssembly> references) : ICSharpCode.Decompiler.Metadata.IAssemblyResolver
{
    public IDisposable? BeginSnapshot()
    {
        // References are immutable and in-memory, so there is no file-system state to snapshot.
        return null;
    }

    public Task<ICSharpCode.Decompiler.Metadata.MetadataFile?> ResolveAsync(ICSharpCode.Decompiler.Metadata.IAssemblyReference reference)
    {
        return Task.FromResult(Resolve(reference));
    }

    public ICSharpCode.Decompiler.Metadata.MetadataFile? Resolve(ICSharpCode.Decompiler.Metadata.IAssemblyReference reference)
    {
        foreach (var r in references)
        {
            if (r.Name.Equals(reference.Name, StringComparison.OrdinalIgnoreCase))
            {
#pragma warning disable CA2000 // Dispose objects before losing scope - ownership transferred to PEFile
                var peReader = new PEReader(r.Bytes);
#pragma warning restore CA2000
                return new ICSharpCode.Decompiler.Metadata.PEFile(r.FileName, peReader);
            }
        }

        logger.LogError("Cannot resolve assembly '{Name}'.", reference.Name);
        return null;
    }

    public Task<ICSharpCode.Decompiler.Metadata.MetadataFile?> ResolveModuleAsync(ICSharpCode.Decompiler.Metadata.MetadataFile mainModule, string moduleName)
    {
        return Task.FromResult(ResolveModule(mainModule, moduleName));
    }

    public ICSharpCode.Decompiler.Metadata.MetadataFile? ResolveModule(ICSharpCode.Decompiler.Metadata.MetadataFile mainModule, string moduleName)
    {
        logger.LogError("Module resolving not implemented ({ModuleName}).", moduleName);
        return null;
    }
}

/// <summary>
/// Inspired by <see href="https://github.com/icsharpcode/ILSpy/blob/61f82d0c2dd9b77a4b5d76767637e24eaa4ee73f/ICSharpCode.ILSpyX/PdbProvider/PortableDebugInfoProvider.cs"/>.
/// </summary>
internal sealed class DebugInfoProvider : ICSharpCode.Decompiler.DebugInfo.IDebugInfoProvider
{
    private readonly ILogger<DebugInfoProvider> logger;
    private readonly MetadataReader? reader;

    public DebugInfoProvider(ILogger<DebugInfoProvider> logger, Stream pdbStream)
    {
        this.logger = logger;

        try
        {
            var readerProvider = MetadataReaderProvider.FromPortablePdbStream(pdbStream);
            reader = readerProvider.GetMetadataReader();
        }
        catch (BadImageFormatException ex)
        {
            logger.LogError(ex, "Cannot create PDB reader.");
        }
    }

    public string Description => "";

    public string SourceFileName => "_";

    public IList<ICSharpCode.Decompiler.DebugInfo.SequencePoint> GetSequencePoints(MethodDefinitionHandle method)
    {
        if (reader is null)
        {
            return [];
        }

        try
        {
            var debugInfo = reader.GetMethodDebugInformation(method);
            var points = debugInfo.GetSequencePoints();
            var result = new List<ICSharpCode.Decompiler.DebugInfo.SequencePoint>();

            foreach (var point in points)
            {
                string documentFileName;
                if (point.Document.IsNil)
                {
                    documentFileName = "";
                }
                else
                {
                    var document = reader.GetDocument(point.Document);
                    documentFileName = reader.GetString(document.Name);
                }

                result.Add(new()
                {
                    Offset = point.Offset,
                    StartLine = point.StartLine,
                    StartColumn = point.StartColumn,
                    EndLine = point.EndLine,
                    EndColumn = point.EndColumn,
                    DocumentUrl = documentFileName,
                });
            }

            return result;
        }
        catch (BadImageFormatException ex)
        {
            logger.LogError(ex, "Cannot read sequence points.");
            return [];
        }
    }

    public IList<ICSharpCode.Decompiler.DebugInfo.Variable> GetVariables(MethodDefinitionHandle method)
    {
        if (reader is null)
        {
            return [];
        }

        try
        {
            var variables = new List<ICSharpCode.Decompiler.DebugInfo.Variable>();

            foreach (var (_, local) in EnumerateLocals(method))
            {
                variables.Add(new(local.Index, reader.GetString(local.Name)));
            }

            return variables;
        }
        catch (BadImageFormatException ex)
        {
            logger.LogError(ex, "Cannot read variables.");
            return [];
        }
    }

    public bool TryGetExtraTypeInfo(MethodDefinitionHandle method, int index, out ICSharpCode.Decompiler.DebugInfo.PdbExtraTypeInfo extraTypeInfo)
    {
        if (reader is not null)
        {
            try
            {
                foreach (var (localHandle, local) in EnumerateLocals(method))
                {
                    if (local.Index == index)
                    {
                        extraTypeInfo = new();

                        foreach (var h in reader.CustomDebugInformation)
                        {
                            var cdi = reader.GetCustomDebugInformation(h);

                            if (cdi.Parent.IsNil || cdi.Parent.Kind != HandleKind.LocalVariable ||
                                localHandle != (LocalVariableHandle)cdi.Parent ||
                                cdi.Value.IsNil || cdi.Kind.IsNil)
                            {
                                continue;
                            }

                            var kind = reader.GetGuid(cdi.Kind);
                            if (kind == Guid.TupleElementNames && extraTypeInfo.TupleElementNames is null)
                            {
                                var blobReader = reader.GetBlobReader(cdi.Value);
                                var list = new List<string?>();

                                while (blobReader.RemainingBytes > 0)
                                {
                                    // Read a UTF8 null-terminated string.
                                    int length = blobReader.IndexOf(0);
                                    string s = blobReader.ReadUTF8(length);

                                    // Skip null terminator.
                                    blobReader.ReadByte();

                                    list.Add(string.IsNullOrWhiteSpace(s) ? null : s);
                                }

                                extraTypeInfo.TupleElementNames = list.ToArray();
                            }
                            else if (kind == Guid.DynamicLocalVariables && extraTypeInfo.DynamicFlags is null)
                            {
                                var blobReader = reader.GetBlobReader(cdi.Value);
                                extraTypeInfo.DynamicFlags = new bool[blobReader.Length * 8];
                                for (int j = 0; blobReader.RemainingBytes > 0;)
                                {
                                    int b = blobReader.ReadByte();
                                    for (int i = 1; i < 0x100; i <<= 1)
                                    {
                                        extraTypeInfo.DynamicFlags[j++] = (b & i) != 0;
                                    }
                                }
                            }

                            if (extraTypeInfo.TupleElementNames != null && extraTypeInfo.DynamicFlags != null)
                            {
                                break;
                            }
                        }

                        return extraTypeInfo.TupleElementNames != null || extraTypeInfo.DynamicFlags != null;
                    }
                }
            }
            catch (BadImageFormatException ex)
            {
                logger.LogError(ex, "Cannot get extra type info.");
            }
        }

        extraTypeInfo = default;
        return false;
    }

    public bool TryGetName(MethodDefinitionHandle method, int index, out string? name)
    {
        if (reader is not null)
        {
            try
            {
                foreach (var (_, local) in EnumerateLocals(method))
                {
                    if (local.Index == index)
                    {
                        name = reader.GetString(local.Name);
                        return true;
                    }
                }
            }
            catch (BadImageFormatException ex)
            {
                logger.LogError(ex, "Cannot get variable name.");
            }
        }

        name = null;
        return false;
    }

    private IEnumerable<(LocalVariableHandle, LocalVariable)> EnumerateLocals(MethodDefinitionHandle method)
    {
        if (reader is null)
        {
            yield break;
        }

        foreach (var scopeHandle in reader.GetLocalScopes(method))
        {
            var scope = reader.GetLocalScope(scopeHandle);
            foreach (var variableHandle in scope.GetLocalVariables())
            {
                yield return (variableHandle, reader.GetLocalVariable(variableHandle));
            }
        }
    }
}

/// <summary>
/// This can throw an exception lazily to prevent the whole compilation from failing
/// which allows inspecting stuff that doesn't depend on the compilation like syntax trees.
/// </summary>
internal sealed class PeFileWithPdbStream(ExceptionDispatchInfo? exception, ICSharpCode.Decompiler.Metadata.PEFile? peFile, MemoryStream? pdbStream) : IDisposable
{
    public ICSharpCode.Decompiler.Metadata.PEFile PeFile
    {
        get
        {
            exception?.Throw();
            return peFile!;
        }
    }

    public MemoryStream? PdbStream
    {
        get
        {
            exception?.Throw();
            return pdbStream;
        }
    }

    public void Dispose()
    {
        peFile?.Dispose();
        pdbStream?.Dispose();
    }
}

internal sealed class TestAdditionalText(string path, SourceText text) : AdditionalText
{
    public TestAdditionalText(string text = "", Encoding? encoding = null, string path = "dummy")
        : this(path, SourceText.From(text, encoding))
    {
    }

    public override string Path => path;

    public override SourceText GetText(CancellationToken cancellationToken = default) => text;
}

internal sealed class TestAnalyzerConfigOptionsProvider : AnalyzerConfigOptionsProvider
{
    public override TestAnalyzerConfigOptions GlobalOptions { get; } = new TestAnalyzerConfigOptions();

    public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => new TestAnalyzerConfigOptions();

    public Dictionary<string, TestAnalyzerConfigOptions> AdditionalTextOptions { get; } = new();

    public override TestAnalyzerConfigOptions GetOptions(AdditionalText textFile)
    {
        // Analyzer callbacks run concurrently, so cache misses must not mutate the dictionary.
        return AdditionalTextOptions.TryGetValue(textFile.Path, out var options)
            ? options
            : new TestAnalyzerConfigOptions();
    }
}

internal sealed class TestAnalyzerConfigOptions : AnalyzerConfigOptions
{
    public Dictionary<string, string> Options { get; } = new(KeyComparer);

    public string this[string name]
    {
        get => Options[name];
        set => Options[name] = value;
    }

    public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value)
        => Options.TryGetValue(key, out value);
}

internal static class Result
{
    public static string Serialize(this Result<string> result)
    {
        return result.TryGetValueOrException(out var value, out var exception)
            ? value
            : exception.SourceException.ToString();
    }
}

internal readonly struct Result<T>
{
    private readonly ExceptionDispatchInfo? _exception;
    private readonly T? _value;

    public Result(ExceptionDispatchInfo exception)
    {
        _exception = exception;
        _value = default;
    }

    public Result(T value)
    {
        _exception = null;
        _value = value;
    }

    public Result(Func<T> factory)
    {
        try
        {
            _exception = null;
            _value = factory();
        }
        catch (Exception ex)
        {
            _exception = ExceptionDispatchInfo.Capture(ex);
            _value = default;
        }
    }

    public T Unwrap()
    {
        if (_exception is { } exception)
        {
            exception.Throw();
            throw exception.SourceException; // unreachable
        }

        return _value!;
    }

    public bool TryGetValue([NotNullWhen(returnValue: true)] out T? value)
    {
        return TryGetValueOrException(out value, out _);
    }

    public bool TryGetValueOrException(
        [NotNullWhen(returnValue: true)] out T? value,
        [NotNullWhen(returnValue: false)] out ExceptionDispatchInfo? exception)
    {
        if (_exception is { } ex)
        {
            value = default;
            exception = ex;
            return false;
        }

        value = _value!;
        exception = null;
        return true;
    }

    public Result<R> Map<R>(Func<T, R> mapper)
    {
        var value = _value;
        return _exception is { } exception
            ? new Result<R>(exception)
            : new Result<R>(() => mapper(value!));
    }
}

/// <summary>
/// Additional data on top of <see cref="CompiledAssembly"/> that are never cached.
/// </summary>
internal sealed class LiveCompilationResult(Action dispose) : IDisposable
{
    public required CompiledAssembly CompiledAssembly { get; init; }

    /// <summary>
    /// Assemblies used to compile <see cref="CompilationInput.Configuration"/>.
    /// </summary>
    public required ImmutableDictionary<string, PathOrData>? CompilerAssemblies { get; init; }

    /// <summary>
    /// Set to <see langword="null"/> if the default options were used.
    /// </summary>
    public required CSharpParseOptions? CSharpParseOptions { get; init; }

    /// <summary>
    /// Set to <see langword="null"/> if the default options were used.
    /// </summary>
    public required CSharpCompilationOptions? CSharpCompilationOptions { get; init; }

    /// <summary>
    /// Additional sources provided by <see cref="IConfig.AdditionalSources"/>.
    /// This is never <see langword="default"/>.
    /// </summary>
    public required ImmutableArray<CSharpSyntaxTree> AdditionalSources { get; init; }

    /// <summary>
    /// Reference assemblies used by the main compilation.
    /// Set to <see langword="default"/> if the default reference assemblies were used.
    /// </summary>
    public required ImmutableArray<PortableExecutableReference>? ReferenceAssemblies { get; init; }

    /// <summary>
    /// Loaded package and SDK analyzer extensions, shared with the language-services workspace.
    /// </summary>
    public required AnalyzerReference? AnalyzerReference { get; init; }

    public required bool RunAnalyzers { get; init; }

    public void Dispose() => dispose();
}
