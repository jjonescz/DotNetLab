using DotNetLab.Lab;

namespace DotNetLab;

public static partial class VersionUtil
{
    private static readonly Lazy<(string? Version, string? CommitHash)> currentBuildInfo = new(GetCurrentBuildInfo);

    [GeneratedRegex(@"^(https?://)?(www\.)?github\.com/(?<owner>[^/]+)/(?<repo>[^/]+)(/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubUrlPattern { get; }

    [GeneratedRegex(@"https:\/\/github\.com\/(?<owner>[^\/\s]+)\/(?<repo>[^\/\s]+)\/commit\/(?<hash>[a-fA-F0-9]{7,40})", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubCommitUrlPattern { get; }

    [GeneratedRegex(@"^Merge (?<hash>[a-fA-F0-9]{40}) into [a-fA-F0-9]{40}$")]
    private static partial Regex MergeCommitMessagePattern { get; }

    public static CommitLink CurrentCommit => field ??= new()
    {
        RepoUrl = "https://github.com/jjonescz/DotNetLab",
        Hash = currentBuildInfo.Value.CommitHash ?? string.Empty,
    };

    /// <summary>
    /// Release version (e.g., <c>v1.2.3</c>) burned in at build time, if any.
    /// </summary>
    public static string? CurrentVersion => currentBuildInfo.Value.Version;

    public static string GetCommitUrl(string repoUrl, string commitHash)
        => $"{repoUrl}/commit/{commitHash}";

    public static bool TryExtractGitHubRepoOwnerAndName(
        string repoUrl,
        [NotNullWhen(returnValue: true)] out string? owner,
        [NotNullWhen(returnValue: true)] out string? name)
    {
        var match = GitHubUrlPattern.Match(repoUrl);
        if (match.Success)
        {
            owner = match.Groups["owner"].Value;
            name = match.Groups["repo"].Value;
            return true;
        }

        owner = null;
        name = null;
        return false;
    }

    public static string? TryGetGitHubRepoOwnerAndName(string repoUrl)
    {
        return TryExtractGitHubRepoOwnerAndName(repoUrl, out var owner, out var name)
            ? $"{owner}/{name}"
            : null;
    }

    public static CommitLink? TryExtractGitHubRepoCommitInfoFromText(string? text)
    {
        if (text != null && GitHubCommitUrlPattern.Match(text) is { Success: true } match)
        {
            return new CommitLink
            {
                RepoUrl = $"https://github.com/{match.Groups["owner"].Value}/{match.Groups["repo"].Value}",
                Hash = match.Groups["hash"].Value,
            };
        }

        return null;
    }

    public static string? TryExtractMergeSourceCommitHash(string? message)
    {
        return message != null && MergeCommitMessagePattern.Match(message) is { Success: true } match
            ? match.Groups["hash"].Value
            : null;
    }

    private static (string? Version, string? CommitHash) GetCurrentBuildInfo()
    {
        var informationalVersion = typeof(VersionUtil).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (informationalVersion is null)
        {
            return default;
        }

        TryParseInformationalVersion(informationalVersion, out var version, out var commitHash);

        // Release builds pass /p:Version=X.Y.Z; other builds keep the SDK default.
        // (v1.0.0 was released long ago, so it cannot be confused with the default.)
        var releaseVersion = string.IsNullOrWhiteSpace(version) || version == "1.0.0" ? null : $"v{version}";
        return (releaseVersion, commitHash);
    }

    public static string GetShortCommitHash(string commitHash)
    {
        if (commitHash.Length < 7)
        {
            return commitHash;
        }

        return commitHash[..7];
    }

    public static bool TryParseInformationalVersion(
        string informationalVersion,
        out string version,
        [NotNullWhen(returnValue: true)] out string? commitHash)
    {
        if (informationalVersion.IndexOf('+') is >= 0 and var plusIndex)
        {
            version = informationalVersion[..plusIndex];
            commitHash = informationalVersion[(plusIndex + 1)..];
            return true;
        }

        version = informationalVersion;
        commitHash = null;
        return false;
    }

    /// <summary>
    /// The reverse of process described at <see href="https://github.com/dotnet/arcade/blob/b04e07acd1b58c16df6812e55946007fced80afe/Documentation/CorePackages/Versioning.md#package-version"/>.
    /// </summary>
    public static bool TryGetBuildNumberFromVersionNumber(string version, [NotNullWhen(returnValue: true)] out string? buildNumber)
    {
        var parts = version.Split('.');

        if (parts.Length < 5)
        {
            buildNumber = null;
            return false;
        }

        var n1 = int.Parse(parts[^2]);
        var n2 = int.Parse(parts[^1]);
        var yy = n1 / 1000;
        n1 -= yy * 1000;
        var mm = n1 / 50;
        n1 -= mm * 50;
        var dd = n1;
        var r = n2 > 100 ? n2 - 100 : n2;
        buildNumber = $"{2000 + yy}{mm:00}{dd:00}.{r}";
        return true;
    }
}
