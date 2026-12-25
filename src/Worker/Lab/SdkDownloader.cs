using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Serialization;

namespace DotNetLab.Lab;

/// <remarks>
/// <para>
/// Files under <c>https://ci.dot.net/</c> are published by official VMR builds
/// (see the corresponding Maestro Promotion Build for the list of files being published).
/// </para>
/// <para>
/// GitHub repository files are downloaded directly from raw.githubusercontent.com,
/// which supports browser CORS requests and does not consume the GitHub REST API quota.
/// The GitHub REST API is used as a fallback for temporary raw-content failures (e.g., rate limits).
/// </para>
/// </remarks>
internal sealed class SdkDownloader(
    HttpClient client)
{
    private const string dotnet = nameof(dotnet);
    private const string sdkRepoOwner = dotnet;
    private const string sdkRepoName = "sdk";
    private const string monoRepoOwner = dotnet;
    private const string monoRepoName = dotnet;
    private const string sdkRepoUrl = $"https://github.com/{sdkRepoOwner}/{sdkRepoName}";
    private const string monoRepoUrl = $"https://github.com/{monoRepoOwner}/{monoRepoName}";
    private const string roslynRepoUrl = "https://github.com/dotnet/roslyn";
    private const string razorRepoUrl = "https://github.com/dotnet/razor";
    private const string versionDetailsRelativePath = "eng/Version.Details.xml";
    private const string sourceManifestRelativePath = "src/source-manifest.json";
    private const string releasesIndexUrl = "https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/releases-index.json";

    private static XmlSerializer VersionDetailsSerializer => field ??= new(typeof(Dependencies));
    private static XmlSerializer MergedManifestSerializer => field ??= new(typeof(MergedManifest));

    private readonly ConcurrentDictionary<string, Task<MergedManifest?>> mergedManifestCache = new();

    public async Task<List<SdkVersionInfo>> GetListAsync()
    {
        try
        {
            var index = await client.GetFromJsonAsync(releasesIndexUrl.WithCorsProxy(), LabWorkerKebabCaseJsonContext.Default.DotNetReleaseIndex);
            var lists = await Task.WhenAll(index.ReleasesIndex.Select(entry => client.GetFromJsonAsync(entry.ReleasesJson.WithCorsProxy(), LabWorkerKebabCaseJsonContext.Default.ReleaseList)));
            return lists.SelectMany(static list => list.Releases.Select(static release => release.ToVersionInfo())).ToList();
        }
        catch (HttpRequestException) { return []; }
        catch (JsonException) { return []; }
    }

    public async Task<SdkInfo> GetInfoAsync(string version)
    {
        CommitLink commit = await getCommitAsync(version);
        return
            // Try dotnet/dotnet (that's where the commit should be located in new .NET versions).
            await tryGetInfoFromMonoRepoAsync(version, commit) ??
            // If that cannot be found, try dotnet/sdk (that's where the commit is located in old .NET versions).
            await getInfoAsync(version, commit);

        async Task<CommitLink> getCommitAsync(string version)
        {
            return await tryGetCommitAsync($"https://dotnetcli.azureedge.net/dotnet/Sdk/{version}/productCommit-win-x64.json")
                ?? await tryGetCommitAsync($"https://ci.dot.net/public/Sdk/{version}/productCommit-win-x64.json")
                ?? throw new InvalidOperationException($"Cannot find commit for .NET SDK version '{version}'.");
        }

        async Task<CommitLink?> tryGetCommitAsync(string url)
        {
            using var response = await client.GetAsync(url.WithCorsProxy());

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var result = await response.Content.TryReadFromJsonAsync(LabWorkerJsonContext.Default.ProductCommit);
            return new() { Hash = result?.Sdk.Commit ?? "", RepoUrl = sdkRepoUrl };
        }

        async Task<SdkInfo> getInfoAsync(string version, CommitLink commit)
        {
            using var response = await GetRepositoryFileResponseAsync(
                sdkRepoOwner,
                sdkRepoName,
                commit.Hash,
                versionDetailsRelativePath);

            if (!response.IsSuccessStatusCode)
            {
                var errorMessage = await GetGitHubErrorMessageAsync(response);
                throw new InvalidOperationException($"Failed to get version details for .NET SDK version '{version}' ({commit.ShortHash}): {errorMessage}");
            }

            using var stream = await response.Content.ReadAsStreamAsync();
            var dependencies = (Dependencies)VersionDetailsSerializer.Deserialize(stream)!;

            var roslynVersion = dependencies.GetVersion(roslynRepoUrl) ?? "";
            var razorVersion = dependencies.GetVersion(razorRepoUrl) ?? "";
            return new()
            {
                SdkVersion = version,
                Commits = [commit],
                RoslynVersion = roslynVersion,
                RazorVersion = razorVersion,
            };
        }

        async Task<SdkInfo?> tryGetInfoFromMonoRepoAsync(string version, CommitLink commit)
        {
            using var response = await GetMonoRepoSourceManifestResponseAsync(commit.Hash);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // The commit is not in dotnet/dotnet, fall back to dotnet/sdk.
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                // Do not fall back to dotnet/sdk for other errors (e.g., rate limiting)
                // since that would just result in a misleading "not found" error.
                var errorMessage = await GetGitHubErrorMessageAsync(response);
                throw new InvalidOperationException($"Failed to get source manifest for .NET SDK version '{version}' ({commit.ShortHash}): {errorMessage}");
            }

            var manifest = await response.Content.TryReadFromJsonAsync(LabWorkerJsonContext.Default.SourceManifest);
            if (manifest is null)
            {
                return null;
            }

            var roslynVersion = manifest.GetRepo(roslynRepoUrl)?.PackageVersion ?? "";
            var razorVersion = manifest.GetRepo(razorRepoUrl)?.PackageVersion ?? "";

            if (string.IsNullOrEmpty(roslynVersion) || string.IsNullOrEmpty(razorVersion))
            {
                // If we have a public version like 10.0.100, we cannot derive the build number from it.
                // However, we can find official build ID in `release.json` asset attached to the corresponding release at the VMR repo.
                if (!VersionUtil.TryGetBuildNumberFromVersionNumber(version, out var buildNumber))
                {
                    buildNumber = await tryGetOfficialBuildIdFromVersionAsync(version);
                }

                // PackageVersion fields are removed from newer source manifests.
                // Try to get the info from MergedManifest.xml file instead.
                if (buildNumber != null && await TryGetMergedManifestAsync(buildNumber) is { } mergedManifest)
                {
                    roslynVersion = mergedManifest.Packages.FirstOrDefault(static p => p.Id == CompilerInfo.Roslyn.PackageId)?.Version ?? roslynVersion;
                    razorVersion = mergedManifest.Packages.FirstOrDefault(static p => p.Id == CompilerInfo.Razor.PackageId)?.Version ?? razorVersion;
                }
            }

            var sdkCommit = manifest.GetRepo(sdkRepoUrl)?.GetCommitLink();
            return new()
            {
                SdkVersion = version,
                Commits =
                [
                    .. sdkCommit is null ? default(ReadOnlySpan<CommitLink>) : [sdkCommit],
                    commit.WithRepoUrl(monoRepoUrl),
                ],
                RoslynVersion = roslynVersion,
                RazorVersion = razorVersion,
            };
        }

        async Task<string?> tryGetOfficialBuildIdFromVersionAsync(string version)
        {
            var url = $"https://github.com/{monoRepoOwner}/{monoRepoName}/releases/download/v{version}/release.json";
            using var response = await client.GetAsync(url.WithCorsProxy());
            if (!response.IsSuccessStatusCode) return null;
            var manifest = await response.Content.TryReadFromJsonAsync(LabWorkerJsonContext.Default.ReleaseManifest);
            return manifest?.OfficialBuildId;
        }
    }

    public static string GetCommitBasedFeedName(string vmrCommit) => $"darc-pub-dotnet-dotnet-{vmrCommit[..8]}";

    public Task<MergedManifest?> TryGetMergedManifestAsync(string buildNumber)
    {
        return mergedManifestCache.GetOrAdd(buildNumber, TryGetMergedManifestNoCacheAsync);
    }

    private async Task<MergedManifest?> TryGetMergedManifestNoCacheAsync(string buildNumber)
    {
        var url = $"https://ci.dot.net/public/assets/manifests/dotnet-dotnet/{buildNumber}/MergedManifest.xml";
        using var response = await client.GetAsync(url.WithCorsProxy());
        if (response.IsSuccessStatusCode)
        {
            using var stream = await response.Content.ReadAsStreamAsync();
            return (MergedManifest)MergedManifestSerializer.Deserialize(stream)!;
        }

        return null;
    }

    public async Task<string?> TryGetSubRepoCommitHashAsync(string monoRepoCommitHash, string subRepoUrl)
    {
        var manifest = await TryGetMonoRepoSourceManifest(monoRepoCommitHash);
        return manifest?.GetRepo(subRepoUrl)?.CommitSha;
    }

    private async Task<SourceManifest?> TryGetMonoRepoSourceManifest(string monoRepoCommitHash)
    {
        using var response = await GetMonoRepoSourceManifestResponseAsync(monoRepoCommitHash);

        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        return await response.Content.TryReadFromJsonAsync(LabWorkerJsonContext.Default.SourceManifest);
    }

    private Task<HttpResponseMessage> GetMonoRepoSourceManifestResponseAsync(string monoRepoCommitHash)
    {
        return GetRepositoryFileResponseAsync(
            monoRepoOwner,
            monoRepoName,
            monoRepoCommitHash,
            sourceManifestRelativePath);
    }

    private async Task<HttpResponseMessage> GetRepositoryFileResponseAsync(
        string owner,
        string repository,
        string reference,
        string path)
    {
        try
        {
            var response = await client.GetAsync(
                $"https://raw.githubusercontent.com/{owner}/{repository}/{reference}/{path}");

            if (response.IsSuccessStatusCode || !ShouldFallbackToGitHubApi(response.StatusCode))
            {
                return response;
            }

            response.Dispose();
        }
        catch (HttpRequestException)
        {
        }
        catch (OperationCanceledException exception) when (exception.InnerException is TimeoutException)
        {
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"https://api.github.com/repos/{owner}/{repository}/contents/{path}?ref={reference}".WithCorsProxy())
        {
            Headers = { { "Accept", "application/vnd.github.raw" } },
        };
        return await client.SendAsync(request);
    }

    private static bool ShouldFallbackToGitHubApi(HttpStatusCode statusCode)
    {
        return statusCode is HttpStatusCode.Forbidden
            or HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests
            || (int)statusCode >= 500;
    }

    private static async Task<string> GetGitHubErrorMessageAsync(HttpResponseMessage response)
    {
        var body = (await response.Content.ReadAsStringAsync()).Trim();

        if (body.Length > 0)
        {
            try
            {
                var error = JsonSerializer.Deserialize(
                    body,
                    LabWorkerJsonContext.Default.GitHubErrorResponse);
                if (error?.Message is { Length: > 0 } message)
                {
                    return message;
                }
            }
            catch (JsonException)
            {
            }

            if (body.Length <= 200)
            {
                return body;
            }
        }

        return $"{(int)response.StatusCode}: {response.ReasonPhrase}";
    }
}

internal sealed class ProductCommit
{
    public required Entry Sdk { get; init; }

    public sealed class Entry
    {
        public required string Commit { get; init; }
    }
}

// Must be public for XmlSerializer.
public sealed class Dependencies
{
    public required List<Dependency> ProductDependencies { get; init; }

    public string? GetVersion(string uri)
    {
        return ProductDependencies.FirstOrDefault(d => d.Uri == uri)?.Version;
    }

    public sealed class Dependency
    {
        public required string Uri { get; init; }
        [XmlAttribute]
        public required string Version { get; init; }
    }
}

// Must be public for XmlSerializer.
[XmlRoot("Build")]
public sealed class MergedManifest
{
    [XmlAttribute] public required string Commit { get; init; }

    [XmlElement(nameof(Package))]
    public required List<Package> Packages { get; init; }

    public sealed class Package
    {
        [XmlAttribute] public required string Id { get; init; }
        [XmlAttribute] public required string Version { get; init; }
    }
}

/// <summary>
/// For <see href="https://github.com/dotnet/dotnet/blob/ddf39a1b4690fbe23aea79c78da67004a5c31094/src/source-manifest.json"/>.
/// </summary>
internal sealed class SourceManifest
{
    public required ImmutableArray<Repo> Repositories { get; init; }

    public Repo? GetRepo(string url) => Repositories.FirstOrDefault(r => r.RemoteUri == url);

    public sealed class Repo
    {
        public string? PackageVersion { get; init; }
        public int? BarId { get; init; }
        public string? Path { get; init; }
        public required string RemoteUri { get; init; }
        public required string CommitSha { get; init; }

        public CommitLink GetCommitLink()
        {
            return new()
            {
                RepoUrl = RemoteUri,
                Hash = CommitSha,
            };
        }
    }
}

/// <summary>
/// For JSON from <see cref="SdkDownloader.releasesIndexUrl"/>.
/// </summary>
internal readonly struct DotNetReleaseIndex
{
    public required ImmutableArray<ChannelInfo> ReleasesIndex { get; init; }

    public readonly struct ChannelInfo
    {
        [JsonPropertyName("releases.json")]
        public required string ReleasesJson { get; init; }
    }

    /// <summary>
    /// For JSON from <see cref="ChannelInfo.ReleasesJson"/>.
    /// </summary>
    public readonly struct ReleaseList
    {
        public required ImmutableArray<Release> Releases { get; init; }
    }

    public readonly struct Release
    {
        public required string ReleaseDate { get; init; }
        public required SdkInfo Sdk { get; init; }

        public SdkVersionInfo ToVersionInfo()
        {
            return new SdkVersionInfo
            {
                Version = Sdk.Version,
                ReleaseDate = ReleaseDate,
            };
        }
    }

    public readonly struct SdkInfo
    {
        public required string Version { get; init; }
    }
}

internal sealed class GitHubErrorResponse
{
    public string? Message { get; init; }
}

internal sealed class NuGetVersionListResponse
{
    public ImmutableArray<string> Versions { get; init; }
}

internal sealed class ReleaseManifest
{
    public string? OfficialBuildId { get; init; }
}
