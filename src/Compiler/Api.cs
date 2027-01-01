using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace DotNetLab;

public static class Config
{
    // Using async local to allow parallel test execution without interference.
    private static readonly AsyncLocal<ConfigCollector> s_instance = new();

    internal static ConfigCollector Instance => s_instance.Value ??= new();

    public static void CSharpParseOptions(Func<CSharpParseOptions, CSharpParseOptions> configure)
        => Instance.CSharpParseOptions(configure);

    public static void CSharpCompilationOptions(Func<CSharpCompilationOptions, CSharpCompilationOptions> configure)
        => Instance.CSharpCompilationOptions(configure);

    public static void CSharpCompilation(Func<CSharpCompilation, CSharpCompilation> configure)
        => Instance.CSharpCompilation(configure);

    public static void EmitOptions(Func<EmitOptions, EmitOptions> configure)
        => Instance.EmitOptions(configure);

    public static void ExtendedEmitOptions(Func<ExtendedEmitOptions, ExtendedEmitOptions> configure)
        => Instance.ExtendedEmitOptions(configure);
}

internal sealed class ConfigCollector : IConfig
{
    private readonly List<Func<CSharpParseOptions, CSharpParseOptions>> cSharpParseOptions = new();
    private readonly List<Func<CSharpCompilationOptions, CSharpCompilationOptions>> cSharpCompilationOptions = new();
    private readonly List<Func<CSharpCompilation, CSharpCompilation>> cSharpCompilation = new();
    private readonly List<Func<EmitOptions, EmitOptions>> emitOptions = new();
    private readonly List<Func<ExtendedEmitOptions, ExtendedEmitOptions>> extendedEmitOptions = new();
    private readonly List<Func<ImmutableArray<SourceFile>, ImmutableArray<SourceFile>>> additionalSources = new();
    private readonly List<Func<RefAssemblyList, RefAssemblyList>> references = new();
    private readonly List<Func<RefAssemblyList>> additionalReferences = new();
    private readonly List<Func<ImmutableArray<AssemblyRecipe>>> additionalAnalyzers = new();

    public bool HasParseOptions => cSharpParseOptions.Count > 0;
    public bool HasCompilationOptions => cSharpCompilationOptions.Count > 0;
    public bool HasEmitOptions => emitOptions.Count > 0 || extendedEmitOptions.Count > 0;
    public bool HasAdditionalSources => additionalSources.Count > 0;
    public bool HasReferences => references.Count > 0 || additionalReferences.Count > 0;
    public bool HasAnalyzers => additionalAnalyzers.Count > 0;

    public void Reset()
    {
        cSharpParseOptions.Clear();
        cSharpCompilationOptions.Clear();
        cSharpCompilation.Clear();
        emitOptions.Clear();
        extendedEmitOptions.Clear();
        additionalSources.Clear();
        references.Clear();
        additionalReferences.Clear();
        additionalAnalyzers.Clear();
    }

    public void CSharpParseOptions(Func<CSharpParseOptions, CSharpParseOptions> configure)
    {
        cSharpParseOptions.Add(configure);
    }

    public void CSharpCompilationOptions(Func<CSharpCompilationOptions, CSharpCompilationOptions> configure)
    {
        cSharpCompilationOptions.Add(configure);
    }

    public void CSharpCompilation(Func<CSharpCompilation, CSharpCompilation> configure)
    {
        cSharpCompilation.Add(configure);
    }

    public void EmitOptions(Func<EmitOptions, EmitOptions> configure)
    {
        emitOptions.Add(configure);
    }

    public void ExtendedEmitOptions(Func<ExtendedEmitOptions, ExtendedEmitOptions> configure)
    {
        extendedEmitOptions.Add(configure);
    }

    public void AdditionalSources(Func<ImmutableArray<SourceFile>, ImmutableArray<SourceFile>> configure)
    {
        additionalSources.Add(configure);
    }

    public void References(Func<RefAssemblyList, RefAssemblyList> configure)
    {
        references.Add(configure);
    }

    public void AdditionalReferences(Func<RefAssemblyList> configure)
    {
        additionalReferences.Add(configure);
    }

    public void AdditionalAnalyzers(Func<ImmutableArray<AssemblyRecipe>> configure)
    {
        additionalAnalyzers.Add(configure);
    }

    public ImmutableArray<AssemblyRecipe> ConfigureAnalyzers()
    {
        if (additionalAnalyzers.Count == 0)
        {
            return [];
        }
        var builder = ImmutableArray.CreateBuilder<AssemblyRecipe>(additionalAnalyzers.Count);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var configure in additionalAnalyzers)
        {
            foreach (var analyzer in configure())
            {
                if (names.Add(analyzer.Name))
                {
                    builder.Add(analyzer);
                }
            }
        }
        return builder.DrainToImmutable();
    }

    public CSharpParseOptions ConfigureCSharpParseOptions(CSharpParseOptions options) => Configure(options, cSharpParseOptions);

    public CSharpCompilationOptions ConfigureCSharpCompilationOptions(CSharpCompilationOptions options) => Configure(options, cSharpCompilationOptions);

    public CSharpCompilation ConfigureCSharpCompilation(CSharpCompilation compilation) => Configure(compilation, cSharpCompilation);

    public ExtendedEmitOptions ConfigureEmitOptions(ExtendedEmitOptions options)
    {
        options = options with { EmitOptions = Configure(options.EmitOptions, emitOptions) };
        return Configure(options, extendedEmitOptions);
    }

    public ImmutableArray<SourceFile> ConfigureAdditionalSources(ImmutableArray<SourceFile> options)
    {
        return Configure(options, additionalSources);
    }

    public RefAssemblyList ConfigureReferences(RefAssemblyList options)
    {
        var list = Configure(options, references);

        foreach (var configure in additionalReferences)
        {
            var additional = configure();
            list = list.AddDiscardingDuplicates(additional);
        }

        return list;
    }

    private static T Configure<T>(T options, List<Func<T, T>> configureList)
    {
        foreach (var configure in configureList)
        {
            options = configure(options);
        }

        return options;
    }
}

internal interface IConfig
{
    void CSharpParseOptions(Func<CSharpParseOptions, CSharpParseOptions> configure);
    void CSharpCompilationOptions(Func<CSharpCompilationOptions, CSharpCompilationOptions> configure);
    void CSharpCompilation(Func<CSharpCompilation, CSharpCompilation> configure);
    void EmitOptions(Func<EmitOptions, EmitOptions> configure);
    void ExtendedEmitOptions(Func<ExtendedEmitOptions, ExtendedEmitOptions> configure);
    void AdditionalSources(Func<ImmutableArray<SourceFile>, ImmutableArray<SourceFile>> configure);
    void References(Func<RefAssemblyList, RefAssemblyList> configure);
    void AdditionalReferences(Func<RefAssemblyList> configure);
    void AdditionalAnalyzers(Func<ImmutableArray<AssemblyRecipe>> configure);
}

public sealed record ExtendedEmitOptions(EmitOptions EmitOptions)
{
    public bool CreatePdbStream { get; init; }
    public bool EmbedTexts { get; init; }

    public ExtendedEmitOptions WithoutPdb()
    {
        return !CreatePdbStream && !EmbedTexts
            ? this
            : this with { CreatePdbStream = false, EmbedTexts = false };
    }

    public ExtendedEmitOptions WithEmbeddedPdb()
    {
        return !CreatePdbStream && EmitOptions.DebugInformationFormat == DebugInformationFormat.Embedded && EmbedTexts
            ? this
            : this with
            {
                CreatePdbStream = false,
                EmitOptions = EmitOptions.WithDebugInformationFormat(DebugInformationFormat.Embedded),
                EmbedTexts = true,
            };
    }
}

public sealed record SourceFile
{
    public required string FileName { get; init; }
    public required string Text { get; init; }

    internal InputCode ToInputCode() => new()
    {
        FileName = FileName,
        Text = Text,
    };
}
