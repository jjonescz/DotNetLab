using NuGet.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DotNetLab.Lab;

public sealed record PackageDependencyInfo
{
    [JsonConstructor]
    public PackageDependencyInfo(string version, CommitLink commit)
    {
        Version = version;
        Commit = commit;
    }

    private PackageDependencyInfo((string Version, CommitLink Commit) arg)
        : this(arg.Version, arg.Commit)
    {
    }

    public PackageDependencyInfo(string assemblyName, Func<PackageDependencyInfo, string?>? versionLink = null)
        : this(FromAssembly(assemblyName))
    {
        VersionLink = versionLink?.Invoke(this);
    }

    public string Version { get; }
    public string? VersionLink { get; init; }
    public CommitLink Commit { get; }
    public CommitLink? CheckoutCommit { get; init; }
    public DisplayLink? AdditionalLink { get; init; }
    public string? AdditionalCommitHash { get; init; }
    public required BuildConfiguration Configuration { get; init; }
    public bool CanChangeBuildConfiguration { get; init; }
    public DateTimeOffset? SnapshotLoadedAt { get; init; }

    private static (string Version, CommitLink Commit) FromAssembly(string assemblyName)
    {
        string version = "";
        string hash = "";
        string repositoryUrl = "";
        foreach (var attribute in Assembly.Load(assemblyName).CustomAttributes)
        {
            switch (attribute.AttributeType.FullName)
            {
                case "System.Reflection.AssemblyInformationalVersionAttribute"
                    when attribute.ConstructorArguments is [{ Value: string informationalVersion }] &&
                        VersionUtil.TryParseInformationalVersion(informationalVersion, out var parsedVersion, out var parsedHash):
                    version = parsedVersion;
                    hash = parsedHash;
                    break;

                case "System.Reflection.AssemblyMetadataAttribute"
                    when attribute.ConstructorArguments is [{ Value: "RepositoryUrl" }, { Value: string repoUrl }]:
                    repositoryUrl = repoUrl;
                    break;
            }
        }

        return (Version: version, Commit: new CommitLink { Hash = hash, RepoUrl = repositoryUrl });
    }
}

public sealed record CommitLink
{
    public required string RepoUrl { get; init; }
    public required string Hash { get; init; }
    public string ShortHash => VersionUtil.GetShortCommitHash(Hash);
    public string Url => string.IsNullOrEmpty(Hash) ? "" : VersionUtil.GetCommitUrl(RepoUrl, Hash);
    public string ReleasesUrl => $"{RepoUrl}/releases";
    public string? OwnerAndName => VersionUtil.TryGetGitHubRepoOwnerAndName(RepoUrl);

    public CommitLink WithRepoUrl(string repoUrl)
    {
        return new CommitLink
        {
            RepoUrl = repoUrl,
            Hash = Hash,
        };
    }
}

public sealed record DisplayLink
{
    public required string Text { get; init; }
    public required string Url { get; init; }
    public string? Description { get; set; }
}

public enum CompilerKind
{
    Roslyn,
    Razor,
}

public sealed record CompilerInfo(
    CompilerKind CompilerKind,
    string RepositoryUrl,
    string PackageId,
    string PackageFolder,
    int BuildDefinitionId,
    string ArtifactNameFormat,
    ImmutableArray<string> AssemblyNames,
    string? NupkgArtifactPath = null,
    string? RehydratePathContains = null)
{
    public static readonly CompilerInfo Roslyn = new(
        CompilerKind: CompilerKind.Roslyn,
        RepositoryUrl: "https://github.com/dotnet/roslyn",
        PackageId: "Microsoft.Net.Compilers.Toolset",
        PackageFolder: "tasks/netcore/bincore",
        BuildDefinitionId: 95, // roslyn-CI
        ArtifactNameFormat: "Transport_Artifacts_Windows_{0}",
        AssemblyNames: ["Microsoft.CodeAnalysis.CSharp", "Microsoft.CodeAnalysis.VisualBasic", "Microsoft.CodeAnalysis"],
        // We don't want to use Roslyn assemblies from Analyzer unit tests for example, because they reference an old Roslyn.
        RehydratePathContains: "Microsoft.CodeAnalysis.CSharp");

    public static readonly CompilerInfo Razor = new(
        CompilerKind: CompilerKind.Razor,
        RepositoryUrl: Roslyn.RepositoryUrl,
        PackageId: "Microsoft.Net.Compilers.Razor.Toolset",
        PackageFolder: "source-generators",
        BuildDefinitionId: Roslyn.BuildDefinitionId,
        ArtifactNameFormat: Roslyn.ArtifactNameFormat,
        AssemblyNames:
        [
            "Microsoft.CodeAnalysis.Razor.Compiler",
            "Microsoft.AspNetCore.Razor.Utilities.Shared",
            "Microsoft.Extensions.ObjectPool",
            .. Roslyn.AssemblyNames,
        ],
        RehydratePathContains: "Razor");

    public static CompilerInfo For(CompilerKind kind)
    {
        return kind switch
        {
            CompilerKind.Roslyn => Roslyn,
            CompilerKind.Razor => Razor,
            _ => throw Util.Unexpected(kind),
        };
    }

    public string NuGetVersionListUrl => SimpleNuGetUtil.GetPackageVersionListUrl(PackageId, SimpleNuGetUtil.DotNetToolsFeedUrl);
    public string PrListUrl => $"{RepositoryUrl}/pulls";
    public string BuildListUrl => SimpleAzDoUtil.GetBuildListUrl(BuildDefinitionId);
    public string BranchListUrl => $"{RepositoryUrl}/branches";
    public string CommitInfoSaveKey = $"{CompilerKind}CommitInfo";
}

internal static partial class CompilerVersionSpecifierPatterns
{
    [GeneratedRegex("""^local:([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}) \((.*)\)$""")]
    public static partial Regex LocalId { get; }
}

public closed record CompilerVersionSpecifier
{
    /// <remarks>
    /// Order matters here. Only the first specifier
    /// which is successfully resolved by a <c>ICompilerDependencyResolver</c>
    /// will be used by the <c>CompilerDependencyProvider</c> and <c>DependencyRegistry</c>.
    /// </remarks>
    public static IEnumerable<CompilerVersionSpecifier> Parse(string? specifier)
    {
        // Null -> use the built-in compiler.
        if (string.IsNullOrWhiteSpace(specifier))
        {
            yield return new BuiltIn();
            yield break;
        }

        if (specifier == "latest")
        {
            yield return new NuGetLatest();
            yield break;
        }

        // Single number -> a PR number or an AzDo build number.
        if (int.TryParse(specifier, out int number) && number > 0)
        {
            yield return new PullRequest(number);
            yield return new Build(number);
            yield break;
        }

        if (NuGetVersion.TryParse(specifier, out var nuGetVersion))
        {
            yield return new NuGet(nuGetVersion);
        }

        if (Path.IsPathFullyQualified(specifier) && Path.IsPathRooted(specifier))
        {
            yield return new Local(specifier);
            yield break;
        }

        if (CompilerVersionSpecifierPatterns.LocalId.Match(specifier) is { Success: true } match)
        {
            yield return new LocalId(match.Groups[1].Value, match.Groups[2].Value);
            yield break;
        }

        yield return new Branch(specifier);
    }

    public sealed record BuiltIn : CompilerVersionSpecifier;
    public sealed record NuGet([property: JsonConverter(typeof(NuGetVersionJsonConverter))] NuGetVersion Version) : CompilerVersionSpecifier;
    public sealed record NuGetLatest : CompilerVersionSpecifier;
    public sealed record Build(int BuildId) : CompilerVersionSpecifier;
    public sealed record PullRequest(int PullRequestNumber) : CompilerVersionSpecifier;
    public sealed record Branch(string BranchName) : CompilerVersionSpecifier;
    public sealed record Local(string Path) : CompilerVersionSpecifier;
    public sealed record LocalId(string Id, string Name) : CompilerVersionSpecifier
    {
        public static string Stringify(string id, string name)
        {
            var result = $"local:{id} ({name})";
            Debug.Assert(CompilerVersionSpecifierPatterns.LocalId.IsMatch(result));
            return result;
        }
    }
}

internal sealed class NuGetVersionJsonConverter : JsonConverter<NuGetVersion>
{
    public override NuGetVersion? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.GetString() is { } s ? NuGetVersion.Parse(s) : null;
    }

    public override void Write(Utf8JsonWriter writer, NuGetVersion value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString());
    }
}

public readonly struct SdkVersionInfo
{
    public required string Version { get; init; }
    public required string ReleaseDate { get; init; }
}

public sealed record SdkInfo
{
    public required string SdkVersion { get; init; }
    public required ImmutableArray<CommitLink> Commits { get; init; }
    public required string RoslynVersion { get; init; }
    public required string RazorVersion { get; init; }
}
