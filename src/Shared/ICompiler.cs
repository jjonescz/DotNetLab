using BlazorMonaco;
using BlazorMonaco.Editor;
using ProtoBuf;
using System.Runtime.Loader;
using System.Text.Json.Serialization;

namespace DotNetLab;

public interface ICompiler : IDisposable
{
    ValueTask<CompiledAssembly> CompileAsync(
        CompilationInput input,
        ImmutableDictionary<string, PathOrData>? assemblies,
        ImmutableDictionary<string, PathOrData>? builtInAssemblies,
        AssemblyLoadContext alc);

    string FormatCode(string code, bool isScript);
}

public readonly union PathOrData(string, ImmutableArray<byte>);

public sealed record CompilationInput
{
    public CompilationInput(Sequence<InputCode> inputs)
    {
        Inputs = inputs;
    }

    public Sequence<InputCode> Inputs { get; }
    public string? Configuration { get; init; }
    public RazorToolchain RazorToolchain { get; init; } = RazorToolchain.SourceGeneratorOrInternalApi;
    public RazorStrategy RazorStrategy { get; init; }
    public CompilationPreferences Preferences { get; init; } = CompilationPreferences.Default;
}

[ProtoContract]
public enum BuildConfiguration
{
    Release,
    Debug,
}

public sealed record CompilerConfiguration
{
    public static CompilerConfiguration Empty => field ??= new();

    public string? Configuration { get; init; }
    public string? RoslynVersion { get; init; }
    public BuildConfiguration RoslynConfiguration { get; init; }
    public string? RazorVersion { get; init; }
    public BuildConfiguration RazorConfiguration { get; init; }
}

[ProtoContract, Flags]
public enum SymbolDisplayKinds
{
    None = 0,
    Public = 1 << 0,
    Internal = 1 << 1,
    Both = Public | Internal,
}

[ProtoContract]
public enum IlDisassembler
{
    IlSpy,
    IlDasm,
}

[ProtoContract]
public enum IlDasmCustomAttributeMode
{
    Binary,
    Verbal,
    Hidden,
}

[ProtoContract]
public enum AsmDisassembler
{
    Live,
    Crossgen,
}

/// <summary>
/// These can be saved locally as user's preferences and
/// also are saved with the input as they affect the output.
/// </summary>
public sealed record CompilationPreferences
{
    public static CompilationPreferences Default { get; } = new()
    {
        ExcludeSingleFileNameInDiagnostics = true,
    };

    // This should NOT be named `ShowSymbols` because old versions had that as `bool` property and so it would fail to deserialize.
    public SymbolDisplayKinds ShowSymbolKinds { get; init; }
    public bool ShowOperations { get; init; }
    public bool ShowBoundNodes { get; init; }
    public bool ShowDeclarationDocument { get; init; }
    public IlDisassembler IlDisassembler { get; init; }
    public IlDasmCustomAttributeMode IlDasmCustomAttributeMode { get; init; }
    public bool DecodeCustomAttributeBlobs { get; init; }
    public bool ShowSequencePoints { get; init; }
    public bool FullIl { get; init; }
    public AsmDisassembler AsmDisassembler { get; init; }
    public bool ExcludeSingleFileNameInDiagnostics { get; init; }
    public bool IncludeHiddenDiagnostics { get; init; }
    public bool RoslynTestDiagnosticFormat { get; init; }
}

[ProtoContract]
public enum RazorToolchain
{
    InternalApi,
    SourceGeneratorOrInternalApi,
    SourceGenerator,
}

public enum RazorStrategy
{
    Runtime,
    DesignTime,
}

[ProtoContract]
public sealed record InputCode
{
    [ProtoMember(1)]
    public required string FileName { get; init; }
    [ProtoMember(2)]
    public required string Text { get; init; }

    public string FileExtension => Path.GetExtension(FileName);
}

public enum DiagnosticDataSeverity
{
    Info,
    Warning,
    Error,
    Hint,
}

[Flags]
public enum DiagnosticTags
{
    None = 0,
    Unnecessary = 1 << 0,
}

public sealed record DiagnosticData(
    string? FilePath,
    DiagnosticDataSeverity Severity,
    string Id,
    string? HelpLinkUri,
    string Message,
    int StartLineNumber,
    int StartColumn,
    int EndLineNumber,
    int EndColumn,
    string? UnmappedFilePath = null,
    int? UnmappedStartLineNumber = null,
    int? UnmappedStartColumn = null,
    int? UnmappedEndLineNumber = null,
    int? UnmappedEndColumn = null,
    DiagnosticTags Tags = DiagnosticTags.None) : IComparable<DiagnosticData>
{
    int IComparable<DiagnosticData>.CompareTo(DiagnosticData? other) => CompareTo(other);

    public int CompareTo(DiagnosticData? other,
        bool excludeFilePath = false,
        bool excludeSeverity = false)
    {
        return Util.Compare(this, other,
            (excludeFilePath, excludeSeverity),
            static (x, arg) => (
                arg.excludeFilePath ? null : x.FilePath,
                x.StartLineNumber,
                x.StartColumn,
                arg.excludeSeverity ? default : x.Severity,
                x.Id,
                x.EndLineNumber,
                x.EndColumn,
                x.HelpLinkUri,
                x.Message,
                arg.excludeFilePath ? null : x.UnmappedFilePath,
                x.UnmappedStartLineNumber,
                x.UnmappedStartColumn,
                x.UnmappedEndLineNumber,
                x.UnmappedEndColumn));
    }
}

public readonly record struct CompilerDiagnosticData(DiagnosticData Data, bool Unmapped)
{
    public string? FilePath => Unmapped ? Data.UnmappedFilePath : Data.FilePath;

    public MarkerData ToMarkerData(Func<MarkerSeverity, MarkerSeverity>? severityMapping = null) => Data.ToMarkerData(unmapped: Unmapped, severityMapping);
}

public sealed class DiagnosticDataComparer(
    bool excludeFilePath = false,
    bool excludeSeverity = false)
    : IEqualityComparer<DiagnosticData>
{
    public bool Equals(DiagnosticData? x, DiagnosticData? y)
    {
        if (x is null)
        {
            return y is null;
        }

        return x.CompareTo(y,
            excludeFilePath: excludeFilePath,
            excludeSeverity: excludeSeverity) == 0;
    }

    public int GetHashCode(DiagnosticData obj)
    {
        return obj.Message.GetHashCode();
    }
}

/// <remarks>
/// <para>
/// Should always serialize to the same JSON (e.g., no unsorted dictionaries)
/// because that is used in template cache tests.
/// Should be also compatible between versions of DotNetLab if possible
/// (because the JSON-serialized values are cached).
/// </para>
/// </remarks>
public sealed record CompiledAssembly(
    ImmutableSortedDictionary<string, CompiledFile> Files,
    ImmutableArray<CompiledFileOutput> GlobalOutputs,
    int NumWarnings,
    int NumErrors,
    ImmutableArray<DiagnosticData> Diagnostics,
    string BaseDirectory)
{
    /// <summary>
    /// Number of entries in <see cref="Diagnostics"/> (from the beginning) which belong to the special configuration file.
    /// </summary>
    public int ConfigDiagnosticCount { get; init; }

    public const string ConfigurationFileName = "Configuration.cs";
    public const string DiagnosticsOutputType = "errors";
    public static readonly string DiagnosticsOutputLabel = "Error List";
    public static readonly string CSharpLanguageId = "csharp";
    public static readonly string DiagnosticsLanguageId = "diagnostics";
    public static readonly string OutputLanguageId = "output";

    public static CompiledAssembly Fail(string output)
    {
        return new(
            BaseDirectory: "/",
            Files: ImmutableSortedDictionary<string, CompiledFile>.Empty,
            Diagnostics: [],
            GlobalOutputs:
            [
                new()
                {
                    // We don't use the standard "Error List" output type here,
                    // so that the output toolbar UI doesn't display options
                    // like "Include hidden diagnostics" which are irrelevant here.
                    Type = "fail",
                    Label = "Failure",
                    EagerText = output,
                },
            ],
            NumErrors: 0,
            NumWarnings: 0);
    }

    public IEnumerable<CompilerDiagnosticData> GetDiagnosticsForFile(string fileName, bool configuration)
    {
        var filePath = BaseDirectory + fileName;

        var builder = new List<CompilerDiagnosticData>();

        var diagnostics = configuration
            ? Diagnostics.Take(ConfigDiagnosticCount)
            : Diagnostics.Skip(ConfigDiagnosticCount);

        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.UnmappedFilePath == filePath)
            {
                builder.Add(new CompilerDiagnosticData(diagnostic, Unmapped: true));
            }
            else if (diagnostic.FilePath == filePath)
            {
                builder.Add(new CompilerDiagnosticData(diagnostic, Unmapped: false));
            }
        }

        return builder.DistinctBy(static d => (
            d.Data.Severity,
            d.Data.Id,
            d.Data.HelpLinkUri,
            d.Data.Message,
            d.Unmapped ? d.Data.UnmappedStartLineNumber : d.Data.StartLineNumber,
            d.Unmapped ? d.Data.UnmappedStartColumn : d.Data.StartColumn,
            d.Unmapped ? d.Data.UnmappedEndLineNumber : d.Data.EndLineNumber,
            d.Unmapped ? d.Data.UnmappedEndColumn : d.Data.EndColumn,
            d.Data.Tags));
    }

    public CompiledFileOutput? GetGlobalOutput(string type)
    {
        return GlobalOutputs.FirstOrDefault(o => o.Type == type);
    }

    public CompiledFileOutput GetRequiredGlobalOutput(string type)
    {
        return GetGlobalOutput(type)
            ?? throw new InvalidOperationException($"Global output of type '{type}' not found.");
    }

    public CompiledFileOutput? GetOutput(string? inputFileName, string outputType)
    {
        if (inputFileName is not null)
        {
            return Files.TryGetValue(inputFileName, out var file)
                ? file.GetOutput(outputType)
                : null;
        }

        return GetGlobalOutput(outputType);
    }

    public CompiledFileOutput GetRequiredOutput(string? inputFileName, string outputType)
    {
        if (inputFileName is not null)
        {
            return Files.TryGetValue(inputFileName, out var file)
                ? file.GetRequiredOutput(outputType)
                : throw new InvalidOperationException($"File '{inputFileName}' not found.");
        }

        return GetRequiredGlobalOutput(outputType);
    }

    public static string GetInputModelUri(string fileName, string? guidOverride = null)
    {
        // Needs to be unique otherwise renaming this model and then adding an input by the same name would crash.
        return $"file:///in/{guidOverride ?? Guid.CreateVersion7().ToString()}/{fileName}";
    }

    public static bool TryParseInputModelUri(string modelUri,
        [NotNullWhen(returnValue: true)] out string? inputFileName)
    {
        if (Util.InputModelUri.Match(modelUri) is { Success: true } match)
        {
            inputFileName = match.Groups["input"].Value;
            return true;
        }

        inputFileName = null;
        return false;
    }

    public static string GetOutputModelUri(string? inputFileName, string outputType)
    {
        return $"file:///out/{Guid.CreateVersion7()}/{outputType}/{inputFileName}";
    }

    public static bool TryParseOutputModelUri(string modelUri,
        [NotNullWhen(returnValue: true)] out string? outputType,
        out string? inputFileName)
    {
        if (Util.OutputModelUri.Match(modelUri) is { Success: true } match)
        {
            outputType = match.Groups["type"].Value;
            inputFileName = match.Groups["input"].ValueSpan is ['/', .. var input]
                ? input.ToString()
                : null;
            return true;
        }

        outputType = null;
        inputFileName = null;
        return false;
    }
}

public sealed record CompiledFile(ImmutableArray<CompiledFileOutput> Outputs)
{
    public CompiledFileOutput? GetOutput(string type)
    {
        return Outputs.FirstOrDefault(o => o.Type == type);
    }

    public CompiledFileOutput GetRequiredOutput(string type)
    {
        return GetOutput(type)
            ?? throw new InvalidOperationException($"Output of type '{type}' not found.");
    }
}

public sealed class CompiledFileOutput
{
    private object? text;

    public required string Type { get; init; }
    public required string Label { get; init; }
    public string? Language { get; init; }

    /// <remarks>
    /// <see cref="JsonIncludeAttribute"/> is explicitly needed because of the non-public setter
    /// (which needs to be internal so the source generator can see it).
    /// </remarks>
    [JsonInclude]
    public string? Text { get; internal set; }

    public CompiledFileOutputMetadata? Metadata { get; set; }

    /// <remarks>
    /// This needs to allow <see langword="null"/> which was historically allowed in cached snippets
    /// (and we want to support deserializing old cached snippets).
    /// </remarks>
    public string? EagerText
    {
        init
        {
            if (value != null)
            {
                SetEagerText(value);
            }
        }
    }

    public Func<ValueTask<string>> LazyText
    {
        init
        {
            text ??= value;
        }
    }

    public Func<ValueTask<(string Text, CompiledFileOutputMetadata? Metadata)>> LazyTextAndMetadata
    {
        init
        {
            text ??= value;
        }
    }

    public Task<CompiledFileLazyResult> LoadAsync(in CompiledFileLoadOptions options = default)
    {
        var result = LoadCoreAsync(options);
        text = result;
        return result;
    }

    [SuppressMessage("Reliability", "CA2012: Use ValueTasks correctly", Justification = "Analyzer broken with extension members")]
    private Task<CompiledFileLazyResult> LoadCoreAsync(in CompiledFileLoadOptions options)
    {
        bool stripExceptionStackTrace = options.StripExceptionStackTrace;

        if (text is null)
        {
            if (options.OutputFactory is null)
            {
                throw new InvalidOperationException($"For uncached lazy texts, {nameof(options.OutputFactory)} must be provided.");
            }

            ValueTask<CompiledFileLazyResult> result;
            try
            {
                result = options.OutputFactory();
            }
            catch (Exception ex)
            {
                return Task.FromResult(handleException(ex));
            }

            return result.SelectAsTask(output =>
            {
                Text = output.Text;
                Metadata = output.Metadata;
                return output;
            },
            handleException);
        }

        if (text is Task<CompiledFileLazyResult> task)
        {
            return task;
        }

        if (text is Func<ValueTask<string>> factory)
        {
            ValueTask<string> result;

            try
            {
                result = factory();
            }
            catch (Exception ex)
            {
                return Task.FromResult(handleException(ex));
            }

            return result.SelectAsTask(t =>
            {
                Text = t;
                return new CompiledFileLazyResult { Text = t };
            },
            handleException);
        }

        if (text is Func<ValueTask<(string Text, CompiledFileOutputMetadata? Metadata)>> factoryWithMetadata)
        {
            ValueTask<(string Text, CompiledFileOutputMetadata? Metadata)> result;
            try
            {
                result = factoryWithMetadata();
            }
            catch (Exception ex)
            {
                return Task.FromResult(handleException(ex));
            }

            return result.SelectAsTask(output =>
            {
                Text = output.Text;
                Metadata = output.Metadata;
                return new CompiledFileLazyResult
                {
                    Text = output.Text,
                    Metadata = output.Metadata,
                };
            },
            handleException);
        }

        throw new InvalidOperationException($"Unrecognized {nameof(CompiledFileOutput)}.{nameof(text)}: {text?.GetType().FullName ?? "null"}");

        // We handle exceptions here so they have all the advantages of output processing, e.g., caching.
        CompiledFileLazyResult handleException(Exception ex)
        {
            var text = ex is DotNetLabException e
                ? e.Message
                : stripExceptionStackTrace
                ? $"{ex.GetType().FullName}: {ex.Message}"
                : ex.ToFullString();
            var metadata = CompiledFileOutputMetadata.SpecialMessage;
            Text = text;
            Metadata = metadata;
            return new CompiledFileLazyResult
            {
                Text = text,
                Metadata = metadata,
            };
        }
    }

    internal void SetEagerText(string value)
    {
        text = Task.FromResult(new CompiledFileLazyResult { Text = value });
        Text = value;
        Metadata = null;
    }
}

public readonly struct CompiledFileLoadOptions
{
    public Func<ValueTask<CompiledFileLazyResult>>? OutputFactory { get; init; }
    public bool StripExceptionStackTrace { get; init; }
}

public readonly struct CompiledFileLazyResult
{
    public required string Text { get; init; }
    public CompiledFileOutputMetadata? Metadata { get; init; }
}

public sealed class CompiledFileOutputMetadata
{
    public static CompiledFileOutputMetadata SpecialMessage => field ??= new() { MessageKind = MessageKind.Special };
    public static CompiledFileOutputMetadata JitAsmUnavailableMessage => field ??= new() { MessageKind = MessageKind.JitAsmUnavailable };

    public MessageKind MessageKind { get; init; }
    public string? SemanticTokens { get; init; }
    public string? InputToOutput { get; init; }
    public string? OutputToInput { get; init; }
    public string? OutputToOutput { get; init; }
}

public enum MessageKind
{
    Normal,
    Special,
    JitAsmUnavailable,
}
