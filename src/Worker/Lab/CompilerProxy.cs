using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Collections.Frozen;
using System.Runtime.Loader;

namespace DotNetLab.Lab;

/// <summary>
/// Can load our compiler project with any given Roslyn/Razor compiler version as dependency.
/// </summary>
internal sealed class CompilerProxy : ICompilerAssemblyLoader
{
    public static readonly string CompilerAssemblyName = "DotNetLab.Compiler";

    private readonly IOptions<CompilerProxyOptions> options;
    private readonly ILogger<CompilerProxy> logger;
    private readonly DependencyRegistry dependencyRegistry;
    private readonly CompilerDependencyProvider compilerDependencies;
    private readonly AssemblyDownloader assemblyDownloader;
    private readonly CompilerLoaderServices loaderServices;
    private readonly IServiceProvider serviceProvider;
    private readonly Lock builtInAssembliesGuard = new();
    private Task<IReadOnlyDictionary<string, AssemblyRecipe>>? builtInAssemblies;
    private LoadedCompiler? loaded;

    public CompilerProxy(
        IOptions<CompilerProxyOptions> options,
        ILogger<CompilerProxy> logger,
        DependencyRegistry dependencyRegistry,
        CompilerDependencyProvider compilerDependencies,
        AssemblyDownloader assemblyDownloader,
        CompilerLoaderServices loaderServices,
        IServiceProvider serviceProvider)
    {
        this.options = options;
        this.logger = logger;
        this.dependencyRegistry = dependencyRegistry;
        this.compilerDependencies = compilerDependencies;
        this.assemblyDownloader = assemblyDownloader;
        this.loaderServices = loaderServices;
        this.serviceProvider = serviceProvider;
    }

    public async Task<CompiledAssembly> CompileAsync(CompilationInput input)
    {
        options.Value.CompilationInputLogger?.Invoke(input, serviceProvider);

        try
        {
            // NOTE: Only explicit compilation should load the compiler.
            //       Until then, language services use the previously-loaded compiler.
            if (loaded is null ||
                loaded.DependencyRegistryIteration != dependencyRegistry.Iteration)
            {
                var previousIteration = dependencyRegistry.Iteration;
                var currentlyLoaded = await LoadCompilerAsync(onlyLoadBuiltInCompiler: false);
                try
                {
                    if (dependencyRegistry.Iteration == previousIteration)
                    {
                        loaded?.Dispose();
                        loaded = currentlyLoaded;
                        currentlyLoaded = null;
                    }
                    else
                    {
                        Debug.Assert(loaded is not null);
                    }
                }
                finally
                {
                    currentlyLoaded?.Dispose();
                }
            }

            // Only the Configuration is compiled against the compiler assemblies, avoid downloading them otherwise.
            var builtInAssemblies = input.Configuration is not null ? await GetBuiltInAssembliesAsync() : null;

            CompiledAssembly result;
            using (loaded.LoadContext.EnterContextualReflection())
            {
                result = await loaded.Compiler.CompileAsync(
                    input,
                    loaded.Assemblies ?? builtInAssemblies,
                    builtInAssemblies,
                    loaded.LoadContext);
            }

            if (loaded.LoadContext is CompilerLoader { LastFailure: { } failure })
            {
                loaded?.Dispose();
                loaded = null;
                throw new InvalidOperationException(
                    $"Failed to load '{failure.AssemblyName}'.", failure.Exception);
            }

            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to compile.");
            return CompiledAssembly.Fail(ex.ToFullString());
        }
    }

    public async Task<ILanguageServices> GetLanguageServicesAsync()
    {
        loaded ??= await LoadCompilerAsync(onlyLoadBuiltInCompiler: true);
        return loaded.LanguageServices.Value;
    }

    public async ValueTask<string> FormatCodeAsync(string code, bool isScript)
    {
        try
        {
            loaded ??= await LoadCompilerAsync(onlyLoadBuiltInCompiler: true);
            return loaded.Compiler.FormatCode(code, isScript);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to format code.");
            return code;
        }
    }

    Task<IReadOnlyDictionary<string, AssemblyRecipe>> ICompilerAssemblyLoader.GetBuiltInCompilerAssembliesAsync()
    {
        return GetBuiltInAssembliesAsync();
    }

    private Task<IReadOnlyDictionary<string, AssemblyRecipe>> GetBuiltInAssembliesAsync()
    {
        lock (builtInAssembliesGuard)
        {
            // Failures (e.g., network errors) are not cached, so the next call tries again.
            if (builtInAssemblies is null or { IsFaulted: true } or { IsCanceled: true })
            {
                builtInAssemblies = LoadBuiltInAssembliesAsync();
            }

            return builtInAssemblies;
        }
    }

    private async Task<IReadOnlyDictionary<string, AssemblyRecipe>> LoadBuiltInAssembliesAsync()
    {
        IEnumerable<string> names =
        [
            CompilerAssemblyName,
            .. CompilerInfo.Razor.AssemblyNames, // includes Roslyn assemblies
            "Microsoft.CodeAnalysis.VisualBasic",
            "Microsoft.CodeAnalysis.Scripting",
            "Microsoft.CodeAnalysis.CSharp.Scripting",
            "Microsoft.CodeAnalysis.Workspaces",
            "Microsoft.CodeAnalysis.CSharp.Workspaces",
            "Microsoft.CodeAnalysis.VisualBasic.Workspaces",
            "Microsoft.CodeAnalysis.Features",
            "Microsoft.CodeAnalysis.CSharp.Features",
            "Microsoft.CodeAnalysis.VisualBasic.Features",
            "Microsoft.CodeAnalysis.CodeStyle",
            "Microsoft.CodeAnalysis.CSharp.CodeStyle",
            "Microsoft.CodeAnalysis.CSharp.Test.Utilities", // RoslynAccess project produces this assembly
            "Microsoft.CodeAnalysis.Razor.UnitTests", // RazorAccess project produces this assembly
            "Microsoft.CodeAnalysis.CSharp.CodeStyle.UnitTests", // RoslynCodeStyleAccess project produces this assembly
            "Microsoft.CodeAnalysis.Workspaces.UnitTests", // RoslynWorkspaceAccess project produces this assembly
        ];

        var recipes = await Task.WhenAll(names.Select(LoadAssemblyAsync));

        return recipes.ToFrozenDictionary(static recipe => recipe.Name);
    }

    private async Task<IReadOnlyDictionary<string, AssemblyRecipe>> LoadAssembliesAsync()
    {
        var assemblies = new Dictionary<string, AssemblyRecipe>();

        await foreach (var dep in dependencyRegistry.GetAssembliesAsync())
        {
            if (assemblies.ContainsKey(dep.Name))
            {
                logger.LogWarning("Assembly already loaded from another dependency: {Name}", dep.Name);
            }

            assemblies[dep.Name] = dep;
        }

        // All assemblies depending on Roslyn/Razor need to be reloaded
        // to avoid type mismatches between assemblies from different contexts.
        // If they are not loaded from the registry, we will reload the built-in ones.
        // We preload all built-in ones that our Compiler project depends on here
        // (we cannot do that inside the AssemblyLoadContext because of async).
        foreach (var (name, assembly) in await GetBuiltInAssembliesAsync())
        {
            assemblies.TryAdd(name, assembly);
        }

        logger.LogDebug("Available assemblies ({Count}): {Assemblies}",
            assemblies.Count,
            assemblies.Keys.JoinToString(", "));

        return assemblies;
    }

    private async Task<AssemblyRecipe> LoadAssemblyAsync(string name)
    {
        return new()
        {
            Name = name,
            FileName = name + ".dll",
            Data = new(
                await LoadAssemblyBytesAsync(name),
                options.Value.AssembliesAreAlwaysInDllFormat ? AssemblyDataFormat.Dll : AssemblyDataFormat.Webcil),
            Source = "Built-in",
            LoadForExecution = false,
        };
    }

    private async Task<ByteArraySourceUnion> LoadAssemblyBytesAsync(string name)
    {
        if (!options.Value.LoadAssembliesFromDisk)
        {
            return await assemblyDownloader.DownloadAsync(name);
        }

        if (options.Value.BuiltInAssemblyProvider is { } provider &&
            await provider(name) is { IsDefault: false } bytes)
        {
            return bytes;
        }

        return Util.GetAssemblyDiskPath(name);
    }

    private async Task<LoadedCompiler> LoadCompilerAsync(bool onlyLoadBuiltInCompiler)
    {
        IReadOnlyDictionary<string, AssemblyRecipe>? assemblies = null;
        var registryIteration = dependencyRegistry.Iteration;
        var registryIsEmpty = dependencyRegistry.IsEmpty;
        var loadBuiltInCompiler = onlyLoadBuiltInCompiler || registryIsEmpty;

        AssemblyLoadContext alc;
        if (loadBuiltInCompiler)
        {
            // Load the built-in compiler.
            alc = AssemblyLoadContext.Default;
        }
        else
        {
            assemblies = await LoadAssembliesAsync();
            alc = new CompilerLoader(loaderServices, assemblies, dependencyRegistry.Iteration);
        }

        using var _ = alc.EnterContextualReflection();
        Assembly compilerAssembly = alc.LoadFromAssemblyName(new(CompilerAssemblyName));
        Type compilerType = compilerAssembly.GetType("DotNetLab.Compiler")!;
        var compilerSelection = onlyLoadBuiltInCompiler
            ? CompilerConfiguration.Empty : compilerDependencies.GetCompilerConfiguration();
        var compiler = (ICompiler)ActivatorUtilities.CreateInstance(serviceProvider, compilerType, compilerSelection)!;
        var languageServices = new Lazy<ILanguageServices>(() =>
        {
            var languageServicesType = compilerAssembly.GetType("DotNetLab.LanguageServices")!;
            return (ILanguageServices)ActivatorUtilities.CreateInstance(serviceProvider, languageServicesType, [compiler, this])!;
        });
        return new()
        {
            LoadContext = alc,
            Compiler = compiler,
            LanguageServices = languageServices,
            Assemblies = assemblies,
            DependencyRegistryIteration = !loadBuiltInCompiler || registryIsEmpty
                ? registryIteration
                // If we are forced to load the built-in compiler (for language services),
                // make sure it won't match dependency registry (unless that's empty),
                // or the next compilation would incorrectly reuse the `loaded` compiler.
                : null,
        };
    }

    private sealed class LoadedCompiler : IDisposable
    {
        public required AssemblyLoadContext LoadContext { get; init; }
        public required ICompiler Compiler { get; init; }
        public required Lazy<ILanguageServices> LanguageServices { get; init; }
        public required int? DependencyRegistryIteration { get; init; }

        /// <summary>
        /// If a custom (not the built-in) compiler version is required, its assemblies will be loaded here.
        /// </summary>
        public required IReadOnlyDictionary<string, AssemblyRecipe>? Assemblies { get; init; }

        public void Dispose()
        {
            if (LoadContext.IsCollectible)
            {
                LoadContext.Unload();
            }

            if (LanguageServices.IsValueCreated)
            {
                LanguageServices.Value.Dispose();
            }

            Compiler.Dispose();
        }
    }
}

internal readonly record struct AssemblyLoadFailure
{
    public required AssemblyName AssemblyName { get; init; }
    public required Exception Exception { get; init; }
}

internal sealed record CompilerLoaderServices(
    ILogger<CompilerLoader> Logger);

internal sealed class CompilerLoader(
    CompilerLoaderServices services,
    IReadOnlyDictionary<string, AssemblyRecipe> knownAssemblies,
    int iteration)
    : AssemblyLoadContext(nameof(CompilerLoader) + iteration, isCollectible: true)
{
    private readonly Dictionary<string, Assembly> loadedAssemblies = new();

    /// <summary>
    /// In production in WebAssembly, the loader exceptions aren't propagated to the caller.
    /// Hence this is used to fail the compilation when assembly loading fails.
    /// </summary>
    public AssemblyLoadFailure? LastFailure { get; set; }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        try
        {
            return LoadCore(assemblyName);
        }
        catch (Exception ex)
        {
            services.Logger.LogError(ex, "Failed to load {AssemblyName}.", assemblyName);
            LastFailure = new() { AssemblyName = assemblyName, Exception = ex };
            throw;
        }
    }

    private Assembly? LoadCore(AssemblyName assemblyName)
    {
        if (assemblyName.Name is { } name)
        {
            if (loadedAssemblies.TryGetValue(name, out var loaded))
            {
                services.Logger.LogDebug("✓ {AssemblyName}", assemblyName);

                return loaded;
            }

            if (knownAssemblies.TryGetValue(name, out var loadedAssembly))
            {
                services.Logger.LogDebug("> {AssemblyName}", assemblyName);

                loadedAssembly.EnsureDllFormat(WebcilUtil.Instance);
                loaded = this.LoadFromByteArraySource(loadedAssembly.Data.Bytes);
                loadedAssemblies.Add(name, loaded);
                return loaded;
            }

            if (!TryLoadFromDefault(assemblyName, out loaded))
            {
                services.Logger.LogDebug("✗ {AssemblyName}", assemblyName);
                return null;
            }

            services.Logger.LogDebug("- {AssemblyName}", assemblyName);
            loadedAssemblies.Add(name, loaded);
            return loaded;
        }

        return null;
    }

    private static bool TryLoadFromDefault(AssemblyName assemblyName, [NotNullWhen(true)] out Assembly? assembly)
    {
        try
        {
            assembly = Default.LoadFromAssemblyName(assemblyName);
            return true;
        }
        catch (FileNotFoundException)
        {
            assembly = null;
            return false;
        }
    }
}
