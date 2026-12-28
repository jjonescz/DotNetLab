using Knapcode.MiniZip;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Frameworks;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Packaging.Signing;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Resolver;
using NuGet.Versioning;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace DotNetLab.Lab;

internal static class NuGetUtil
{
    extension(PackageSource packageSource)
    {
        public bool IsNuGetOrg => SimpleNuGetUtil.IsNuGetOrgHost(packageSource.SourceUri.Host);
    }

    private static readonly VersionRange anyVersionRange = VersionRange.Parse("*-*");

    extension(VersionRange range)
    {
        /// <summary>
        /// This is like <see cref="VersionRange.AllFloating"/> (floating is required
        /// for <see cref="VersionRange.FindBestMatch"/> to find the latest in a list of similar versions)
        /// but not deprecated and with nicer <see cref="VersionRange.OriginalString"/>.
        /// </summary>
        public static VersionRange Any => anyVersionRange;

        public bool IsExact([NotNullWhen(returnValue: true)] out NuGetVersion? exactVersion)
        {
            if (range.HasLowerAndUpperBounds &&
                range.MinVersion == range.MaxVersion &&
                range.IsMinInclusive &&
                range.IsMaxInclusive &&
                range.MinVersion != null)
            {
                exactVersion = range.MinVersion;
                return true;
            }

            exactVersion = null;
            return false;
        }
    }

    internal static async Task<ImmutableArray<LoadedAssembly>> GetAssembliesFromNupkgAsync(
        Stream nupkgStream,
        NuGetDllFilter dllFilter,
        string forPackage,
        Func<string, Task<byte[]>>? readDocumentationAsync = null)
    {
        using var zipArchive = await ZipArchive.CreateAsync(nupkgStream, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: null);
        using var reader = new PackageArchiveReader(zipArchive);
        var files = reader.GetFiles().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var loadDocumentation = dllFilter is not CompilerNuGetDllFilter and not AnalyzerNuGetDllFilter;
        var fileLookup = loadDocumentation
            ? files.ToDictionary(static file => file, StringComparer.OrdinalIgnoreCase)
            : null;
        return files
            .Where(dllFilter.GetFilter(files, forPackage))
            .Select(file =>
            {
                ZipArchiveEntry entry = reader.GetEntry(file);
                using var entryStream = entry.Open();
                var buffer = new byte[entry.Length];
                entryStream.ReadExactly(buffer);

                Func<Task<ImmutableArray<byte>>>? documentationLoader = null;
                string? documentationPath;
                if (fileLookup?.TryGetValue(
                    documentationPath = Path.ChangeExtension(file, ".xml"),
                    out var documentationFile) == true)
                {
                    documentationLoader = readDocumentationAsync == null
                        ? null
                        : new Func<Task<ImmutableArray<byte>>>(async () =>
                            ImmutableCollectionsMarshal.AsImmutableArray(
                                await readDocumentationAsync(documentationFile)))
                            // On failure, we return an empty doc which roslyn caches,
                            // hence we can memoize even failures (retries would not be useful).
                            .Memoize();
                }

                return new LoadedAssembly()
                {
                    Name = Path.GetFileNameWithoutExtension(file),
                    Data = ImmutableCollectionsMarshal.AsImmutableArray(buffer),
                    DocumentationLoader = documentationLoader,
                    Format = AssemblyDataFormat.Dll,
                };
            })
            .ToImmutableArray();
    }

    internal static async Task<ImmutableArray<LoadedAssembly>> GetAssembliesFromNupkgAsync(
        ZipDirectoryReader reader,
        ZipDirectory zipDirectory,
        NuGetDllFilter dllFilter,
        string forPackage,
        Func<string, Task<byte[]>>? readDocumentationAsync = null)
    {
        var files = zipDirectory.Entries.Select(static e => e.GetName());
        var filter = dllFilter.GetFilter(files, forPackage);
        var loadDocumentation = dllFilter is not CompilerNuGetDllFilter and not AnalyzerNuGetDllFilter;
        var entries = loadDocumentation
            ? zipDirectory.Entries
                .DistinctBy(static e => e.GetName(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static e => e.GetName(), StringComparer.OrdinalIgnoreCase)
            : null;
        var assemblyEntries = zipDirectory.Entries
            .Where(entry => filter(entry.GetName()))
            .ToArray();
        return await assemblyEntries
            .SelectAsArrayAsync(async entry =>
            {
                var bytes = await reader.ReadFileDataAsync(zipDirectory, entry);

                Func<Task<ImmutableArray<byte>>>? documentationLoader = null;
                string? documentationPath = Path.ChangeExtension(entry.GetName(), ".xml");
                if (entries?.TryGetValue(documentationPath, out var documentationEntry) == true)
                {
                    documentationLoader = readDocumentationAsync == null
                        ? null
                        : new Func<Task<ImmutableArray<byte>>>(async () =>
                            ImmutableCollectionsMarshal.AsImmutableArray(
                                await readDocumentationAsync(documentationEntry.GetName())))
                            // On failure, we return an empty doc which roslyn caches,
                            // hence we can memoize even failures (retries would not be useful).
                            .Memoize();
                }

                return new LoadedAssembly()
                {
                    Name = Path.GetFileNameWithoutExtension(entry.GetName()),
                    Data = ImmutableCollectionsMarshal.AsImmutableArray(bytes),
                    DocumentationLoader = documentationLoader,
                    Format = AssemblyDataFormat.Dll,
                };
            });
    }
}

internal sealed class NuGetDownloaderPlugin(
    IServiceProvider services,
    Lazy<NuGetDownloader> nuGetDownloader)
    : ICompilerDependencyResolver, INuGetDownloader
{
    public Task<PackageDependency?> TryResolveCompilerAsync(
        CompilerInfo info,
        CompilerVersionSpecifier specifier,
        BuildConfiguration configuration)
    {
        if (specifier is CompilerVersionSpecifier.NuGetLatest or CompilerVersionSpecifier.NuGet)
        {
            return nuGetDownloader.Value.TryResolveCompilerAsync(info, specifier, configuration);
        }

        return Task.FromResult<PackageDependency?>(null);
    }

    public Task<NuGetResults> DownloadAsync(
        Set<NuGetDependency> dependencies,
        string targetFramework,
        bool loadForExecution,
        Version? compilerRoslynVersion = null)
    {
        var parsed = "empty".Equals(targetFramework, StringComparison.OrdinalIgnoreCase)
            ? NuGetFramework.AnyFramework
            : NuGetFramework.Parse(targetFramework);
        var filter = ActivatorUtilities.CreateInstance<LibNuGetDllFilter>(services, parsed);
        NuGetDllFilter? analyzerFilter = compilerRoslynVersion is { } roslynVersion
            ? new AnalyzerNuGetDllFilter(roslynVersion)
            : null;
        return nuGetDownloader.Value.DownloadAsync(dependencies, parsed, filter, loadForExecution, analyzerFilter);
    }
}

internal sealed class NuGetOptions
{
    public bool NoCache { get; set; }
}

internal readonly record struct DependencyKey
{
    public required Set<NuGetDependency> Dependencies { get; init; }
    public required NuGetFramework TargetFramework { get; init; }
    public required NuGetDllFilter DllFilter { get; init; }
    public NuGetDllFilter? AnalyzerFilter { get; init; }
    public required bool LoadForExecution { get; init; }
}

internal readonly record struct PackageKey
{
    public required PackageIdentity PackageIdentity { get; init; }
    public required NuGetDllFilter DllFilter { get; init; }
}

/// <summary>
/// Gives one operation in a dependency-resolution pass exclusive access to probe a source.
/// A successful probe unlocks concurrent requests. A later source failure quarantines the source
/// until an already-in-flight request proves that the source is available again.
/// </summary>
internal sealed class NuGetSourceState
{
    private enum State
    {
        Unknown,
        Probing,
        Available,
        Unavailable,
    }

    private readonly TaskCompletionSource<bool> initialProbe = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock stateLock = new();
    private State state;

    internal async Task<T?> TryRunAsync<T>(
        Func<Task<T?>> action,
        Func<Exception, bool> isSourceFailure,
        Action<Exception> onSourceFailure)
        where T : class
    {
        if (!await WaitForAvailabilityAsync())
        {
            return null;
        }

        try
        {
            var result = await action();
            MarkAvailable();
            return result;
        }
        catch (Exception ex) when (isSourceFailure(ex))
        {
            MarkUnavailable();
            onSourceFailure(ex);
            return null;
        }
        catch
        {
            MarkAvailable();
            throw;
        }
    }

    private async Task<bool> WaitForAvailabilityAsync()
    {
        lock (stateLock)
        {
            if (state == State.Available)
            {
                return true;
            }

            if (state == State.Unavailable)
            {
                return false;
            }

            if (state == State.Unknown)
            {
                state = State.Probing;
                return true;
            }
        }

        await initialProbe.Task;

        lock (stateLock)
        {
            return state == State.Available;
        }
    }

    private void MarkAvailable()
    {
        lock (stateLock)
        {
            if (state == State.Probing)
            {
                initialProbe.TrySetResult(true);
            }

            state = State.Available;
        }
    }

    private void MarkUnavailable()
    {
        lock (stateLock)
        {
            if (state == State.Probing)
            {
                initialProbe.TrySetResult(false);
            }

            state = State.Unavailable;
        }
    }
}

internal sealed class NuGetDownloader : ICompilerDependencyResolver
{
    private const string NuGetOrgSourceUrl = "https://api.nuget.org/v3/index.json";
    private static readonly Uri NuGetOrgSourceUri = new(NuGetOrgSourceUrl);

    private readonly ILogger<NuGetDownloader> logger;
    private readonly SdkDownloader sdkDownloader;
    private readonly SourceCacheContext cacheContext;
    private readonly ImmutableArray<Lazy<INuGetResourceProvider>> providers;
    private readonly ImmutableArray<SourceRepository> repositories;
    private readonly Lazy<Task<SourceRepository?>> redirectedNuGetOrgRepository;
    private readonly HttpClient httpClient;
    private readonly HttpZipProvider httpZipProvider;
    private readonly ConcurrentDictionary<DependencyKey, NuGetResults> dependencyCache = new();
    private readonly ConcurrentDictionary<PackageKey, PackageDependency> packageCache = new();

    public NuGetDownloader(
        ILogger<NuGetDownloader> logger,
        IOptions<NuGetOptions> options,
        CorsClientHandler corsClientHandler,
        SdkDownloader sdkDownloader)
    {
        this.logger = logger;
        this.sdkDownloader = sdkDownloader;

        providers =
        [
            new(() => new RegistrationResourceV3Provider()),
            new(() => new DependencyInfoResourceV3Provider()),
            new(() => new CustomHttpHandlerResourceV3Provider(corsClientHandler)),
            new(() => new HttpSourceResourceProvider()),
            new(() => new ServiceIndexResourceV3Provider()),
            new(() => new RemoteV3FindPackageByIdResourceProvider()),
            new(() => new PackageMetadataResourceV3Provider()),
        ];
        IEnumerable<string> sources =
        [
            // NuGet.org should be tried first because it supports more efficient range requests.
            NuGetOrgSourceUrl,
            "https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-tools/nuget/v3/index.json",
            "https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-libraries/nuget/v3/index.json",
            "https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-public/nuget/v3/index.json",
        ];
        repositories = sources.SelectAsArray(url => Repository.CreateSource(providers, url));

        bool noCache = options.Value.NoCache;
        cacheContext = noCache
            ? new SourceCacheContext
            {
                NoCache = true,
                DirectDownload = true,
                GeneratedTempFolder = Directory.CreateTempSubdirectory().FullName,
            }
            : new SourceCacheContext();

        httpClient = new HttpClient(corsClientHandler);
        httpClient.WithDefaultUserAgent();
        httpZipProvider = new HttpZipProvider(httpClient);
        redirectedNuGetOrgRepository = new(TryCreateRedirectedNuGetOrgRepositoryAsync);
    }

    private async Task<ImmutableArray<SourceRepository>> GetRepositoriesAsync()
    {
        var redirectedRepository = await redirectedNuGetOrgRepository.Value;
        if (redirectedRepository == null)
        {
            return repositories;
        }

        var builder = ImmutableArray.CreateBuilder<SourceRepository>(repositories.Length + 1);
        for (int index = 0; index < repositories.Length; index++)
        {
            builder.Add(repositories[index]);
            if (index == 0)
            {
                builder.Add(redirectedRepository);
            }
        }

        return builder.ToImmutable();
    }

    private async Task<SourceRepository?> TryCreateRedirectedNuGetOrgRepositoryAsync()
    {
        if (!OperatingSystem.IsBrowser())
        {
            return null;
        }

        try
        {
            using var response = await httpClient.GetAsync(NuGetOrgSourceUri, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Cannot discover redirected NuGet.org source because '{Source}' returned {StatusCode}.",
                    NuGetOrgSourceUri,
                    response.StatusCode);
                return null;
            }

            var redirectedUri = response.RequestMessage?.RequestUri;
            if (redirectedUri == null || Uri.Compare(
                redirectedUri,
                NuGetOrgSourceUri,
                UriComponents.HttpRequestUrl,
                UriFormat.SafeUnescaped,
                StringComparison.OrdinalIgnoreCase) == 0)
            {
                return null;
            }

            SimpleNuGetUtil.RegisterNuGetOrgHost(redirectedUri.Host);
            logger.LogInformation(
                "Discovered redirected NuGet.org source '{RedirectedSource}' from '{Source}'.",
                redirectedUri,
                NuGetOrgSourceUri);
            return Repository.CreateSource(providers, redirectedUri.ToString());
        }
        catch (Exception ex) when (IsSourceFailure(ex))
        {
            logger.LogWarning(ex,
                "Cannot discover redirected NuGet.org source from '{Source}'.",
                NuGetOrgSourceUri);
            return null;
        }
    }

    public async Task<NuGetResults> DownloadAsync(
        Set<NuGetDependency> dependencies,
        NuGetFramework targetFramework,
        NuGetDllFilter dllFilter,
        bool loadForExecution,
        NuGetDllFilter? analyzerFilter = null)
    {
        var key = new DependencyKey
        {
            Dependencies = dependencies,
            TargetFramework = targetFramework,
            DllFilter = dllFilter,
            AnalyzerFilter = analyzerFilter,
            LoadForExecution = loadForExecution,
        };

        if (dependencyCache.TryGetValue(key, out var result))
        {
            return result;
        }

        result = await DownloadNoCacheAsync(dependencies, targetFramework, dllFilter, loadForExecution, analyzerFilter);
        return dependencyCache.GetOrAdd(key, result);
    }

    private async Task<NuGetResults> DownloadNoCacheAsync(
        Set<NuGetDependency> dependencies,
        NuGetFramework targetFramework,
        NuGetDllFilter dllFilter,
        bool loadForExecution,
        NuGetDllFilter? analyzerFilter)
    {
        var errors = new ConcurrentDictionary<NuGetDependency, ConcurrentBag<string>>();
        var dependencyInfos = new ConcurrentDictionary<(Comparable<string, Comparers.String.OrdinalIgnoreCase> Id, VersionRange? Range), Task<SourcePackageDependencyInfo?>>();
        var sourceStates = new ConcurrentDictionary<SourceRepository, NuGetSourceState>();
        var sourceRepositories = await GetRepositoriesAsync();

        void enqueueDependency(NuGetDependency dependency, VersionRange? range, NuGetDependency forErrors)
        {
            var key = (dependency.PackageId, range);
            dependencyInfos.GetOrAdd(key, _ => collectDependenciesAsync(dependency, range, forErrors));
        }

        async Task<SourcePackageDependencyInfo?> collectDependenciesAsync(NuGetDependency dependency, VersionRange? range, NuGetDependency forErrors)
        {
            if (range == null)
            {
                addError(forErrors, $"Cannot parse version range '{dependency.VersionRange}' of package '{dependency.PackageId}'.");
                return null;
            }

            // If we have a range, find the best version.
            if (!range.IsExact(out var version))
            {
                foreach (var repository in sourceRepositories)
                {
                    var best = await TryFindBestVersionAsync(
                        repository,
                        dependency.PackageId,
                        range,
                        sourceStates.GetOrAdd(repository, static _ => new()));
                    if (best != null)
                    {
                        version = best;
                        break;
                    }
                }
            }

            if (version == null)
            {
                addError(forErrors, $"Cannot find a version for package '{dependency.PackageId}' in range '{range}'.");
                return null;
            }

            SourcePackageDependencyInfo? dep = null;

            foreach (var repository in sourceRepositories)
            {
                dep = await TryResolvePackageAsync(
                    repository,
                    new PackageIdentity(dependency.PackageId, version),
                    targetFramework,
                    sourceStates.GetOrAdd(repository, static _ => new()));
                if (dep == null)
                {
                    continue;
                }

                // Recursively collect dependencies.
                foreach (var subDependency in dep.Dependencies)
                {
                    var nuGetDependency = new NuGetDependency
                    {
                        PackageId = subDependency.Id,
                        VersionRange = string.Empty,
                    };
                    enqueueDependency(nuGetDependency, subDependency.VersionRange, forErrors: forErrors);
                }

                break;
            }

            if (dep == null)
            {
                addError(forErrors, $"Cannot find info for package '{dependency.PackageId}@{version}'.");
            }

            return dep;
        }

        foreach (var dependency in dependencies.Value)
        {
            enqueueDependency(dependency,
                range: VersionRange.TryParse(dependency.VersionRange, out var range) ? range : null,
                forErrors: dependency);
        }

        // Wait for all tasks to finish (they can be added recursively so we need a loop).
        SourcePackageDependencyInfo?[] rawDependencyValues;
        do
        {
            rawDependencyValues = await Task.WhenAll(dependencyInfos.Values);
        }
        while (rawDependencyValues.Length != dependencyInfos.Count);

        // Remove dependencies with errors.
        var dependencyValues = rawDependencyValues.SelectNonNull(static d => d);

        if (!dependencyValues.Any())
        {
            return new NuGetResults
            {
                Assemblies = [],
                Analyzers = [],
                Errors = getErrors(),
            };
        }

        var targetIds = dependencyValues.Select(static d => d.Id);

        // Resolve versions given the available ranges.
        var context = new PackageResolverContext(
            DependencyBehavior.Lowest,
            targetIds: targetIds,
            requiredPackageIds: [],
            packagesConfig: [],
            preferredVersions: [],
            availablePackages: dependencyValues,
            packageSources: sourceRepositories.Select(static r => r.PackageSource),
            NullLogger.Instance);
        var resolved = new PackageResolver().Resolve(context, CancellationToken.None);

        var lookup = dependencies.Value.ToDictionary(static d => d.PackageId);

        // Download DLLs.
        var results = await Task.WhenAll(resolved.Select(async Task<(IEnumerable<RefAssembly> References, IEnumerable<RefAssembly> Analyzers)?> (package) =>
        {
            var depTask = (await dependencyInfos.FirstOrDefaultAsync(
                async p => p.Value is { } depTask &&
                    p.Key.Id.Equals(package.Id) &&
                    (await depTask)?.Version == package.Version))
                .Value;

            if (depTask == null || await depTask is not { } dep)
            {
                reportError(package, $"Dependency info of resolved package '{package.Id}@{package.Version}' not found.");
                return null;
            }

            ImmutableArray<LoadedAssembly> loadedAssemblies;
            ImmutableArray<LoadedAssembly> loadedAnalyzers = [];

            try
            {
                var identity = new PackageIdentity(dep.Id, dep.Version);
                Task<NuGetDownloadablePackageResult>? sharedDownload = null;
                Task<NuGetDownloadablePackageResult> resultFactory()
                {
                    return sharedDownload ??= Task.FromResult(Download(dep)
                        ?? throw new InvalidOperationException($"Download info of '{dep.Id}@{dep.Version}' not found."));
                }

                var packageDependency = GetOrCreatePackageDependency(identity, dllFilter, resultFactory);
                loadedAssemblies = await packageDependency.Assemblies.Value;

                if (analyzerFilter is not null)
                {
                    var analyzerDependency = GetOrCreatePackageDependency(identity, analyzerFilter, resultFactory);
                    loadedAnalyzers = await analyzerDependency.Assemblies.Value;
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to load assemblies for package '{PackageId}@{Version}'.", package.Id, package.Version);
                reportError(package, $"Failed to load assemblies for package '{package.Id}@{package.Version}': {ex.Message}");
                return null;
            }

            string source = $"NuGet: {dep.DownloadUri}";

            return (
                References: loadedAssemblies.Select(loadedAssembly => ToRefAssembly(loadedAssembly, source, loadForExecution)),
                Analyzers: loadedAnalyzers.Select(loadedAssembly => ToRefAssembly(loadedAssembly, source, loadForExecution: false)));
        }));

        var loaded = results.Where(static r => r.HasValue).Select(static r => r.GetValueOrDefault());
        var assemblies = loaded
            .SelectMany(static r => r.References)
            .ToImmutableArray();
        var analyzers = loaded
            .SelectMany(static r => r.Analyzers)
            .ToImmutableArray();

        return new()
        {
            Assemblies = assemblies,
            Analyzers = analyzers,
            Errors = getErrors(),
        };

        static RefAssembly ToRefAssembly(LoadedAssembly loadedAssembly, string source, bool loadForExecution)
        {
            return new()
            {
                Name = loadedAssembly.Name,
                FileName = loadedAssembly.Name + ".dll",
                Bytes = loadedAssembly.DataAsDll,
                Documentation = loadedAssembly.Documentation,
                DocumentationLoader = loadedAssembly.DocumentationLoader,
                Source = source,
                LoadForExecution = loadForExecution,
            };
        }

        void addError(NuGetDependency dependency, string message)
        {
            errors.GetOrAdd(dependency, _ => []).Add(message);
        }

        void reportError(PackageIdentity identity, string message)
        {
            if (lookup.TryGetValue(identity.Id, out var dependency))
            {
                addError(dependency, message);
            }
            else
            {
                throw new InvalidOperationException(message);
            }
        }

        IReadOnlyDictionary<NuGetDependency, IReadOnlyList<string>> getErrors()
        {
            if (errors.IsEmpty)
            {
                return ReadOnlyDictionary<NuGetDependency, IReadOnlyList<string>>.Empty;
            }

            return errors.ToDictionary(
                static p => p.Key,
                static IReadOnlyList<string> (p) => p.Value.ToList());
        }
    }

    private async Task<NuGetVersion?> TryFindBestVersionAsync(
        SourceRepository repository,
        string packageId,
        VersionRange range,
        NuGetSourceState sourceState)
    {
        return await sourceState.TryRunAsync(
            async () =>
            {
                var findPackageById = await repository.GetResourceAsync<FindPackageByIdResource>();
                var versions = await findPackageById!.GetAllVersionsAsync(
                    packageId,
                    cacheContext,
                    NullLogger.Instance,
                    CancellationToken.None);
                return range.FindBestMatch(versions);
            },
            IsSourceFailure,
            ex => LogSourceFailure(repository, ex, $"find versions for package '{packageId}'"));
    }

    private async Task<SourcePackageDependencyInfo?> TryResolvePackageAsync(
        SourceRepository repository,
        PackageIdentity packageIdentity,
        NuGetFramework framework,
        NuGetSourceState sourceState)
    {
        return await sourceState.TryRunAsync(
            async () =>
            {
                var depResource = await repository.GetResourceAsync<DependencyInfoResource>();
                return await depResource!.ResolvePackage(
                    packageIdentity,
                    framework,
                    cacheContext,
                    NullLogger.Instance,
                    CancellationToken.None);
            },
            IsSourceFailure,
            ex => LogSourceFailure(repository, ex, $"resolve package '{packageIdentity}'"));
    }

    private static bool IsSourceFailure(Exception ex)
    {
        return ex is FatalProtocolException or HttpRequestException;
    }

    private void LogSourceFailure(SourceRepository repository, Exception exception, string operation)
    {
        logger.LogWarning(exception,
            "Failed to {Operation} from NuGet source '{Source}'. Trying the next source.",
            operation,
            repository.PackageSource.Source);
    }

    public async Task<PackageDependency> DownloadAsync(
        string packageId,
        VersionRange range,
        NuGetDllFilter dllFilter)
    {
        var sourceStates = new ConcurrentDictionary<SourceRepository, NuGetSourceState>();
        SourceRepository? repository;
        if (range.IsExact(out var exactVersion))
        {
            repository = null;
        }
        else
        {
            // NOTE: The first source feed that has a matching version wins. That is to save on HTTP requests.

            // If range "any" is used, demote nuget.org-compatible feeds which usually don't have the latest compiler builds.
            var sourceRepositories = await GetRepositoriesAsync();
            var orderedRepositories = VersionRange.Any.Equals(range)
                ? [.. sourceRepositories.Where(static repository => !repository.PackageSource.IsNuGetOrg), .. sourceRepositories.Where(static repository => repository.PackageSource.IsNuGetOrg)]
                : sourceRepositories;

            var results = orderedRepositories.ToAsyncEnumerable()
                .Select(async repository => (
                    repository,
                    Version: await TryFindBestVersionAsync(
                        repository,
                        packageId,
                        range,
                        sourceStates.GetOrAdd(repository, static _ => new()))))
                .Where(t => t.Version != null);
            var result = await results.FirstOrNullAsync() ??
                throw new InvalidOperationException($"Package '{packageId}@{range.OriginalString}' not found.");
            repository = result.repository;
            exactVersion = result.Version!;
        }

        return Download(packageId, repository, exactVersion, dllFilter, sourceStates: sourceStates);
    }

    public PackageDependency Download(
        string packageId,
        SourceRepository? repository,
        NuGetVersion version,
        NuGetDllFilter dllFilter,
        Func<Task<string?>>? fallbackFeedUrl = null,
        ConcurrentDictionary<SourceRepository, NuGetSourceState>? sourceStates = null)
    {
        sourceStates ??= new();
        var packageIdentity = new PackageIdentity(packageId, version);
        return GetOrCreatePackageDependency(packageIdentity, dllFilter, async () =>
        {
            var repos = repository is { } r
                ? AsyncEnumerable.Create(r)
                : (await GetRepositoriesAsync()).ToAsyncEnumerable();

            return await repos
                .Concat(createFallbackRepositoryAsync())
                .SelectNonNull(async Task<NuGetDownloadablePackageResult?> (repository) =>
                {
                    var dep = await TryResolvePackageAsync(
                        repository,
                        packageIdentity,
                        NuGetFramework.AnyFramework,
                        sourceStates.GetOrAdd(repository, static _ => new()));
                    return Download(dep);
                })
                .FirstOrDefaultAsync()
                ?? throw new InvalidOperationException(
                    $"Failed to download '{packageId}@{version}'.");
        });

        async IAsyncEnumerable<SourceRepository> createFallbackRepositoryAsync()
        {
            if (fallbackFeedUrl != null && await fallbackFeedUrl() is { } url)
            {
                yield return Repository.CreateSource(providers, url);
            }
        }
    }

    private PackageDependency GetOrCreatePackageDependency(PackageIdentity packageIdentity, NuGetDllFilter dllFilter, Func<Task<NuGetDownloadablePackageResult>> resultFactory)
    {
        var key = new PackageKey { PackageIdentity = packageIdentity, DllFilter = dllFilter };
        return packageCache.GetOrAdd(key, _ =>
        {
            var package = new NuGetDownloadablePackage(dllFilter, resultFactory);
            return new PackageDependency
            {
                Info = new(package.GetInfoAsync),
                Assemblies = new(package.GetAssembliesAsync),
            };
        });
    }

    private NuGetDownloadablePackageResult? Download(SourcePackageDependencyInfo? dep)
    {
        if (dep?.DownloadUri is { } url)
        {
            // Only nuget.org is known to support range requests needed by the ZipDirectoryReader.
            // Outside browser, use full nupkg because it's persistently cached.
            var useRangeRequests = OperatingSystem.IsBrowser() && dep.Source!.PackageSource.IsNuGetOrg;
            var rangeRequestUrl = useRangeRequests ? url.WithCorsProxy() : url;

            return new()
            {
                Logger = logger,
                CacheContext = cacheContext,
                DependencyInfo = dep,
                Zip = useRangeRequests
                    ? new Func<Task<ZipDirectory?>>(async () =>
                    {
                        try
                        {
                            using var reader = await httpZipProvider.GetReaderAsync(rangeRequestUrl);
                            return await reader.ReadAsync();
                        }
                        catch (Exception e)
                        {
                            // The exception message can be long (e.g., it contains all headers)
                            // but those can be inspected in dev tools anyway, so we include only the first line.
                            logger.LogWarning("Cannot download package '{PackageId}@{Version}' using range requests from '{Url}': {Message}",
                                dep.Id, dep.Version, rangeRequestUrl, e.Message.GetFirstLine());

                            // If range requests don't work for some reason, we will fall back to FindPackageByIdResource.
                            return null;
                        }
                    }).Memoize()
                    : null,
                ZipReaderFactory = useRangeRequests
                    ? () => httpZipProvider.GetReaderAsync(rangeRequestUrl)
                    : null,
                NupkgStream = new(() => DownloadNupkgAsync(dep)),
            };
        }

        return null;
    }

    /// <summary>
    /// Downloads the nupkg from the source it was resolved from.
    /// </summary>
    private async Task<Stream> DownloadNupkgAsync(SourcePackageDependencyInfo dep)
    {
        var stream = new MemoryStream();
        var findPackageById = await dep.Source!.GetResourceAsync<FindPackageByIdResource>();
        if (!await findPackageById!.CopyNupkgToStreamAsync(
            dep.Id,
            dep.Version,
            stream,
            cacheContext,
            NullLogger.Instance,
            CancellationToken.None))
        {
            throw new InvalidOperationException(
                $"Failed to download package '{dep.Id}@{dep.Version}' from '{dep.Source.PackageSource.Source}'.");
        }

        return stream;
    }

    public async Task<PackageDependency?> TryResolveCompilerAsync(
        CompilerInfo info,
        CompilerVersionSpecifier specifier,
        BuildConfiguration configuration)
    {
        if (specifier is CompilerVersionSpecifier.NuGetLatest)
        {
            return await DownloadAsync(info.PackageId, VersionRange.Any, new CompilerNuGetDllFilter(info.PackageFolder));
        }
        else if (specifier is CompilerVersionSpecifier.NuGet nuGetSpecifier)
        {
            return Download(
                info.PackageId,
                null,
                nuGetSpecifier.Version,
                new CompilerNuGetDllFilter(info.PackageFolder),
                fallbackFeedUrl: async () =>
                {
                    if (!VersionUtil.TryGetBuildNumberFromVersionNumber(nuGetSpecifier.Version.ToString(), out var buildNumber))
                    {
                        return null;
                    }

                    if (await sdkDownloader.TryGetMergedManifestAsync(buildNumber) is not { } mergedManifest)
                    {
                        return null;
                    }

                    return $"https://pkgs.dev.azure.com/dnceng/public/_packaging/{SdkDownloader.GetCommitBasedFeedName(mergedManifest.Commit)}/nuget/v3/index.json";
                });
        }
        else
        {
            return null;
        }
    }
}

internal sealed class NuGetDownloadablePackageResult
{
    public required Microsoft.Extensions.Logging.ILogger Logger { get; init; }
    public required SourceCacheContext CacheContext { get; init; }
    public required SourcePackageDependencyInfo DependencyInfo { get; init; }
    public required Func<Task<ZipDirectory?>>? Zip { get; init; }
    public required Func<Task<ZipDirectoryReader>>? ZipReaderFactory { get; init; }
    public required Lazy<Task<Stream>> NupkgStream { get; init; }
    // Shared by all nuspec and assembly readers of the cached stream.
    public AsyncLock NupkgStreamLock { get; } = new();

    private volatile bool rangeRequestsFailed;

    /// <summary>
    /// Runs <paramref name="action"/> using range requests if available.
    /// If range requests fail, they are disabled for this package and the caller should fall back to <see cref="NupkgStream"/>.
    /// </summary>
    public async Task<Optional<T>> TryUseRangeRequestsAsync<T>(Func<ZipDirectoryReader, ZipDirectory, Task<Optional<T>>> action)
    {
        if (rangeRequestsFailed ||
            Zip is not { } zipFactory ||
            ZipReaderFactory is not { } readerFactory)
        {
            return new None();
        }

        try
        {
            if (await zipFactory() is not { } zipDirectory)
            {
                return new None();
            }

            using var zipReader = await readerFactory();
            return await action(zipReader, zipDirectory);
        }
        catch (Exception ex)
        {
            rangeRequestsFailed = true;
            Logger.LogWarning("Cannot read package '{PackageId}@{Version}' using range requests from '{Url}', falling back to full download: {Message}",
                DependencyInfo.Id, DependencyInfo.Version, DependencyInfo.DownloadUri, ex.Message.GetFirstLine());
            return new None();
        }
    }

    public async Task<NuspecReader> GetNuspecReaderAsync()
    {
        if (await TryReadZipFileAsync(static path => PackageHelper.IsManifest(path)) is byte[] nuspecBytes)
        {
            return new NuspecReader(new MemoryStream(nuspecBytes));
        }

        var nupkgStream = await NupkgStream.Value;
        using var streamLock = await NupkgStreamLock.LockAsync();
        nupkgStream.Position = 0;
        using var reader = new PackageArchiveReader(nupkgStream, leaveStreamOpen: true);
        // NuspecReader eagerly loads the XML, so it can outlive the archive reader and stream lock.
        return reader.NuspecReader;
    }

    public async Task<byte[]> ReadZipFileAsync(string path)
    {
        if (await TryReadZipFileAsync(candidate => candidate.Equals(path, StringComparison.OrdinalIgnoreCase)) is byte[] bytes)
        {
            return bytes;
        }

        var nupkgStream = await NupkgStream.Value;
        using var streamLock = await NupkgStreamLock.LockAsync();
        nupkgStream.Position = 0;
        return await ReadNupkgFileCoreAsync(nupkgStream, path);
    }

    public async Task<byte[]> ReadNupkgFileAsync(string path)
    {
        var nupkgStream = await NupkgStream.Value;
        using var streamLock = await NupkgStreamLock.LockAsync();
        nupkgStream.Position = 0;
        return await ReadNupkgFileCoreAsync(nupkgStream, path);
    }

    private static async Task<byte[]> ReadNupkgFileCoreAsync(Stream nupkgStream, string path)
    {
        using var reader = new PackageArchiveReader(nupkgStream, leaveStreamOpen: true);
        var entry = reader.GetEntry(path);
        var buffer = new byte[entry.Length];
        using var entryStream = entry.Open();
        await entryStream.ReadExactlyAsync(buffer);
        return buffer;
    }

    private Task<Optional<byte[]>> TryReadZipFileAsync(Func<string, bool> predicate)
    {
        return TryUseRangeRequestsAsync<byte[]>(async (zipReader, zipDirectory) =>
        {
            if (zipDirectory.Entries.FirstOrDefault(e => predicate(e.GetName())) is not { } entry)
            {
                return new None();
            }

            return await zipReader.ReadFileDataAsync(zipDirectory, entry);
        });
    }
}

internal abstract class NuGetDllFilter : IEquatable<NuGetDllFilter>
{
    public abstract Func<string, bool> GetFilter(IEnumerable<string> allFiles, string forPackage);

    public static bool IsDll(string filePath)
    {
        return filePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
            !filePath.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase);
    }

    public abstract bool Equals(NuGetDllFilter? other);

    public sealed override bool Equals(object? obj)
    {
        return obj is NuGetDllFilter filter && Equals(filter);
    }

    public abstract override int GetHashCode();
}

internal sealed class CompilerNuGetDllFilter(string folder) : NuGetDllFilter
{
    public string Folder { get; } = folder;

    public override Func<string, bool> GetFilter(IEnumerable<string> allFiles, string forPackage) => Include;

    public bool Include(string filePath)
    {
        // Get only DLL files directly in the specified folder
        // and starting with `Microsoft.`.
        return IsDll(filePath) &&
            filePath.StartsWith(Folder, StringComparison.OrdinalIgnoreCase) &&
            filePath.LastIndexOf('/') is int lastSlashIndex &&
            lastSlashIndex == Folder.Length &&
            filePath.AsSpan(lastSlashIndex + 1).StartsWith("Microsoft.", StringComparison.Ordinal);
    }

    public override bool Equals(NuGetDllFilter? other)
    {
        return other is CompilerNuGetDllFilter filter &&
            string.Equals(Folder, filter.Folder, StringComparison.OrdinalIgnoreCase);
    }

    public override int GetHashCode()
    {
        return StringComparer.OrdinalIgnoreCase.GetHashCode(Folder);
    }
}

internal class SingleLevelNuGetDllFilter(string folder, int level) : NuGetDllFilter
{
    public string Folder { get; } = folder;
    public int Level { get; } = level;

    public override Func<string, bool> GetFilter(IEnumerable<string> allFiles, string forPackage) => Include;

    protected virtual bool AdditionalFilter(string filePath) => true;

    public bool Include(string filePath)
    {
        return IsDll(filePath) &&
            filePath.StartsWith(Folder, StringComparison.OrdinalIgnoreCase) &&
            filePath.Count('/') == Level &&
            AdditionalFilter(filePath);
    }

    public override bool Equals(NuGetDllFilter? other)
    {
        return other is SingleLevelNuGetDllFilter filter &&
            Level == filter.Level &&
            string.Equals(Folder, filter.Folder, StringComparison.OrdinalIgnoreCase);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Level, StringComparer.OrdinalIgnoreCase.GetHashCode(Folder));
    }
}

internal sealed class TargetFrameworkNuGetDllFilter(string folder, int level) : SingleLevelNuGetDllFilter(folder, level)
{
    protected override bool AdditionalFilter(string filePath)
    {
        return !filePath.EndsWith(".Thunk.dll", StringComparison.OrdinalIgnoreCase) &&
            !filePath.EndsWith(".Wrapper.dll", StringComparison.OrdinalIgnoreCase);
    }

    public override bool Equals(NuGetDllFilter? other)
    {
        return other is TargetFrameworkNuGetDllFilter && base.Equals(other);
    }
}

internal sealed class AnalyzerNuGetDllFilter(Version compilerRoslynVersion) : NuGetDllFilter
{
    public Version CompilerRoslynVersion { get; } = compilerRoslynVersion;

    /// <summary>
    /// Selects analyzer DLLs for the loaded compiler.
    /// Keeps language-neutral <c>analyzers/dotnet</c> helpers, C# DLLs, and at most one compatible
    /// <c>roslynN.N</c> tree. Skips Visual Basic and roslyn folders newer than
    /// <see cref="CompilerRoslynVersion"/>.
    /// See https://learn.microsoft.com/en-us/nuget/guides/analyzers-conventions.
    /// </summary>
    public override Func<string, bool> GetFilter(IEnumerable<string> allFiles, string forPackage)
    {
        var analyzerDlls = allFiles
            .Where(file => IsDll(file) && file.StartsWith("analyzers/", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (!analyzerDlls.Any())
        {
            return static _ => false;
        }

        // Analyzer layout: https://learn.microsoft.com/en-us/nuget/guides/analyzers-conventions
        // analyzers/dotnet/*.dll is language-neutral; analyzers/dotnet/cs/*.dll is C#-specific
        // and commonly depends on the parent folder. Skip vb/ and roslyn folders newer than
        // the loaded compiler. If roslynN.N folders exist, keep only the newest compatible
        // tree (do not load roslyn3.11 together with roslyn4.4).
        var usableFolders = analyzerDlls
            .Select(GetAnalyzerFolder)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(folder => IsUsableAnalyzerFolder(folder, CompilerRoslynVersion))
            .ToList();

        if (usableFolders.Count == 0)
        {
            return static _ => false;
        }

        var selectedRoslynVersion = usableFolders.Max(GetRoslynFolderVersion);
        var hasRoslynFolder = selectedRoslynVersion > new Version(0, 0);

        var allowedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in usableFolders)
        {
            if (TryGetRoslynFolderVersion(folder, out var version))
            {
                if (version == selectedRoslynVersion)
                {
                    allowedFolders.Add(folder);
                }
                continue;
            }

            // Language-neutral helpers (analyzers/dotnet/*.dll). Needed even when a roslynN.N/cs DLL is selected.
            if (folder.Equals("analyzers/dotnet/", StringComparison.OrdinalIgnoreCase))
            {
                allowedFolders.Add(folder);
                continue;
            }
            // Unversioned C# generators. Skip when a roslynN.N tree exists so the same
            // [Generator] is not loaded from both analyzers/dotnet/cs and roslyn4.4/cs.
            if (!hasRoslynFolder &&
                folder.Equals("analyzers/dotnet/cs/", StringComparison.OrdinalIgnoreCase))
            {
                allowedFolders.Add(folder);
            }
        }
        return filePath =>
            IsDll(filePath) &&
            allowedFolders.Contains(GetAnalyzerFolder(filePath));
    }

    public override bool Equals(NuGetDllFilter? other) =>
        other is AnalyzerNuGetDllFilter filter &&
        CompilerRoslynVersion == filter.CompilerRoslynVersion;

    public override int GetHashCode() => CompilerRoslynVersion.GetHashCode();

    static string GetAnalyzerFolder(string filePath)
    {
        int slash = filePath.LastIndexOf('/');
        return slash < 0 ? filePath : filePath[..(slash + 1)];
    }

    static bool IsUsableAnalyzerFolder(string folder, Version compilerRoslynVersion)
    {
        if (FolderIsVisualBasic(folder))
        {
            return false;
        }

        if (TryGetRoslynFolderVersion(folder, out var version))
        {
            return version <= compilerRoslynVersion;
        }

        // Looks like analyzers/dotnet/roslyn... but "4.4/cs" would no longer happen.
        // If the prefix matched and parse failed, reject rather than accept.
        return !folder.StartsWith("analyzers/dotnet/roslyn", StringComparison.OrdinalIgnoreCase);
    }

    static bool FolderIsVisualBasic(string folder)
    {
        return folder.Contains("/vb/", StringComparison.OrdinalIgnoreCase);
    }

    static Version GetRoslynFolderVersion(string folder)
    {
        return TryGetRoslynFolderVersion(folder, out var version)
            ? version
            : new Version(0, 0);
    }

    static bool TryGetRoslynFolderVersion(ReadOnlySpan<char> folder, out Version version)
    {
        const string prefix = "analyzers/dotnet/roslyn";
        version = null!;
        if (!folder.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ReadOnlySpan<char> rest = folder[prefix.Length..];
        int slash = rest.IndexOf('/');
        ReadOnlySpan<char> versionSpan = slash < 0 ? rest : rest[..slash];
        return Version.TryParse(versionSpan, out version!);
    }
}

internal sealed class LibNuGetDllFilter(ILogger<LibNuGetDllFilter> logger, NuGetFramework targetFramework) : NuGetDllFilter
{
    public NuGetFramework TargetFramework { get; } = targetFramework;

    public override Func<string, bool> GetFilter(IEnumerable<string> allFiles, string forPackage)
    {
        using var reader = new VirtualPackageReader(allFiles);
        var group = reader.GetLibItems()
            .GetNearest(TargetFramework);

        if (group is null)
        {
            logger.LogWarning("No lib DLLs found in '{Package}' for target framework '{TargetFramework}'.\nFiles:\n{Files}",
                forPackage, TargetFramework, allFiles.JoinToString("\n", " - ", ""));

            return static _ => false;
        }

        var set = group.Items.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return filePath =>
        {
            return IsDll(filePath) &&
                set.Contains(filePath);
        };
    }

    public override bool Equals(NuGetDllFilter? other)
    {
        return other is LibNuGetDllFilter filter &&
            Equals(TargetFramework, filter.TargetFramework);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(TargetFramework);
    }

    private sealed class VirtualPackageReader(IEnumerable<string> files)
        : PackageReaderBase(DefaultFrameworkNameProvider.Instance)
    {
        public override IEnumerable<string> GetFiles()
        {
            return files;
        }

        public override IEnumerable<string> GetFiles(string folder)
        {
            return files.Where(file => file.StartsWith(folder, StringComparison.OrdinalIgnoreCase));
        }

        protected override void Dispose(bool disposing)
        {
        }

        #region Stubs

        public override bool CanVerifySignedPackages(SignedPackageVerifierSettings verifierSettings)
        {
            throw new NotImplementedException();
        }

        public override IEnumerable<string> CopyFiles(string destination, IEnumerable<string> packageFiles, ExtractPackageFileDelegate extractFile, NuGet.Common.ILogger logger, CancellationToken token)
        {
            throw new NotImplementedException();
        }

        public override Task<byte[]> GetArchiveHashAsync(HashAlgorithmName hashAlgorithm, CancellationToken token)
        {
            throw new NotImplementedException();
        }

        public override string GetContentHash(CancellationToken token, Func<string>? getUnsignedPackageHash = null)
        {
            throw new NotImplementedException();
        }

        public override Task<PrimarySignature?> GetPrimarySignatureAsync(CancellationToken token)
        {
            throw new NotImplementedException();
        }

        public override Stream GetStream(string path)
        {
            throw new NotImplementedException();
        }

        public override Task<bool> IsSignedAsync(CancellationToken token)
        {
            throw new NotImplementedException();
        }

        public override Task ValidateIntegrityAsync(SignatureContent signatureContent, CancellationToken token)
        {
            throw new NotImplementedException();
        }

        #endregion
    }
}

internal sealed class NuGetDownloadablePackage(
    NuGetDllFilter dllFilter,
    Func<Task<NuGetDownloadablePackageResult>> resultFactory)
{
    private readonly AsyncLazy<NuGetDownloadablePackageResult> result = new(resultFactory);

    public async Task<PackageDependencyInfo> GetInfoAsync()
    {
        var result = await this.result;

        // Try extracting from metadata endpoint (to avoid downloading the nupkg just to extract the nuspec out of it).
        var metadataResource = await result.DependencyInfo.Source!.GetResourceAsync<PackageMetadataResource>();
        var metadata = await metadataResource!.GetMetadataAsync(
            new PackageIdentity(result.DependencyInfo.Id, result.DependencyInfo.Version),
            result.CacheContext,
            NullLogger.Instance,
            CancellationToken.None);
        var commitLink = VersionUtil.TryExtractGitHubRepoCommitInfoFromText(metadata?.Description);

        if (commitLink is null)
        {
            // Fallback to extracting the info from nuspec.
            var nuspecReader = await result.GetNuspecReaderAsync();
            var repoMetadata = nuspecReader.GetRepositoryMetadata();
            commitLink = new()
            {
                RepoUrl = repoMetadata.Url,
                Hash = repoMetadata.Commit,
            };
        }

        var version = result.DependencyInfo.Version.ToString();
        return new(
            version: version,
            commit: commitLink)
        {
            VersionLink = SimpleNuGetUtil.TryGetPackageDetailUrl(
                packageId: result.DependencyInfo.Id,
                version: version,
                feedUrl: result.DependencyInfo.Source.PackageSource.SourceUri),
            Configuration = BuildConfiguration.Release,
        };
    }

    public async Task<ImmutableArray<LoadedAssembly>> GetAssembliesAsync()
    {
        var result = await this.result;
        string forPackage = $"{result.DependencyInfo.Id}@{result.DependencyInfo.Version}";
        if (await result.TryUseRangeRequestsAsync<ImmutableArray<LoadedAssembly>>(async (zipReader, zipDirectory) =>
            await NuGetUtil.GetAssembliesFromNupkgAsync(
                zipReader,
                zipDirectory,
                dllFilter,
                forPackage,
                result.ReadZipFileAsync)) is ImmutableArray<LoadedAssembly> assemblies)
        {
            return assemblies;
        }

        var nupkgStream = await result.NupkgStream.Value;
        using var streamLock = await result.NupkgStreamLock.LockAsync();
        nupkgStream.Position = 0;
        return await NuGetUtil.GetAssembliesFromNupkgAsync(
            nupkgStream,
            dllFilter,
            forPackage,
            result.ReadNupkgFileAsync);
    }
}

internal sealed class CustomHttpHandlerResourceV3Provider : ResourceProvider
{
    private readonly CorsClientHandler corsClientHandler;

    public CustomHttpHandlerResourceV3Provider(CorsClientHandler corsClientHandler)
        : base(typeof(HttpHandlerResource), nameof(CustomHttpHandlerResourceV3Provider))
    {
        this.corsClientHandler = corsClientHandler;
    }

    public override Task<Tuple<bool, INuGetResource?>> TryCreate(SourceRepository source, CancellationToken token)
    {
        return Task.FromResult(TryCreate(source));
    }

    private Tuple<bool, INuGetResource?> TryCreate(SourceRepository source)
    {
        if (source.PackageSource.IsHttp)
        {
#pragma warning disable CA2000 // Dispose objects before losing scope - ownership transferred to HttpHandlerResourceV3
            var messageHandler = new ServerWarningLogHandler(corsClientHandler);
#pragma warning restore CA2000
            return new(true, new HttpHandlerResourceV3(corsClientHandler, messageHandler));
        }

        return new(false, null);
    }
}

internal sealed class CorsClientHandler : LoggingHttpClientHandler
{
    public CorsClientHandler(
        ILogger<LoggingHttpClientHandler> logger,
        IOptions<HttpClientOptions> options)
        : base(logger, options)
    {
        if (!OperatingSystem.IsBrowser())
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
        }
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri?.AbsolutePath.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase) == true &&
            !SimpleNuGetUtil.IsNuGetOrgHost(request.RequestUri.Host))
        {
            request.RequestUri = request.RequestUri.WithCorsProxy();
        }

        return base.SendAsync(request, cancellationToken);
    }
}
