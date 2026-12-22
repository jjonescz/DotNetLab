#!/usr/bin/env dotnet

using System.IO.Compression;
using System.Text.Json.Nodes;

if (args.Length != 2 || string.IsNullOrWhiteSpace(args[0]) || string.IsNullOrWhiteSpace(args[1]))
{
    Console.Error.WriteLine(
        "Usage: download-bundle-size-baseline.cs <Android|Web|Windows> <destination>");
    return 1;
}

var repository = Environment.GetEnvironmentVariable("GITHUB_REPOSITORY");
if (string.IsNullOrWhiteSpace(repository))
{
    throw new InvalidOperationException("GITHUB_REPOSITORY is required.");
}

if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GH_TOKEN")))
{
    throw new InvalidOperationException("GH_TOKEN is required.");
}

var platform = args[0] switch
{
    var value when value.Equals("Android", StringComparison.OrdinalIgnoreCase) => Platform.Android,
    var value when value.Equals("Web", StringComparison.OrdinalIgnoreCase) => Platform.Web,
    var value when value.Equals("Windows", StringComparison.OrdinalIgnoreCase) => Platform.Windows,
    _ => throw new ArgumentOutOfRangeException(nameof(args), args[0], "Unknown platform."),
};
var configuration = getConfiguration(platform);
var destination = Path.GetFullPath(args[1]);
Directory.CreateDirectory(destination);

var staging = await findStagingBaselineAsync(repository, configuration);
var release = await findReleaseBaselineAsync(repository, configuration);
var candidates = new[] { staging, release }
    .OfType<Baseline>()
    .ToArray();
if (candidates.Length == 0)
{
    throw new InvalidOperationException(
        $"No staging artifact or release asset was found for {platform}.");
}

var baseline = candidates.MaxBy(candidate => candidate.Timestamp);

var version = string.Empty;
var versionCode = string.Empty;
string bundlePath;
if (baseline.Kind == BaselineKind.Staging)
{
    string metadataPath;
    if (platform == Platform.Web)
    {
        bundlePath = Path.Combine(destination, "bundle");
        await runGitHubAsync(
            "run", "download", baseline.Id!,
            "--repo", repository,
            "--name", "web-staging",
            "--dir", bundlePath);
        var metadataDirectory = Path.Combine(destination, "metadata");
        await runGitHubAsync(
            "run", "download", baseline.Id!,
            "--repo", repository,
            "--name", "web-staging-metadata",
            "--dir", metadataDirectory);
        metadataPath = Path.Combine(metadataDirectory, "metadata.json");
    }
    else
    {
        await runGitHubAsync(
            "run", "download", baseline.Id!,
            "--repo", repository,
            "--name", configuration.ArtifactNames[0],
            "--dir", destination);
        metadataPath = Path.Combine(destination, "staging", "metadata.json");
        bundlePath = platform == Platform.Windows
            ? Path.Combine(destination, "portable", "win-x64")
            : getSingleAndroidPackage(destination);
    }

    var metadata = JsonNode.Parse(await File.ReadAllTextAsync(metadataPath));
    version = metadata?["version"]?.GetValue<string>() ?? string.Empty;
    if (platform == Platform.Android)
    {
        versionCode = metadata?["version_code"]?.GetValue<int>().ToString() ?? string.Empty;
    }
}
else
{
    await runGitHubAsync(
        "release", "download", baseline.Id!,
        "--repo", repository,
        "--pattern", configuration.ReleaseAsset,
        "--dir", destination);
    var assetPath = Path.Combine(destination, configuration.ReleaseAsset);
    version = baseline.Id!.TrimStart('v');

    if (platform == Platform.Android)
    {
        bundlePath = assetPath;
        versionCode = await getAndroidVersionCodeAsync(bundlePath);
    }
    else
    {
        bundlePath = Path.Combine(destination, "extracted");
        ZipFile.ExtractToDirectory(assetPath, bundlePath);
    }
}

if (string.IsNullOrWhiteSpace(version))
{
    throw new InvalidOperationException(
        $"The selected {platform} baseline does not contain a version.");
}

if (platform == Platform.Android && string.IsNullOrWhiteSpace(versionCode))
{
    throw new InvalidOperationException(
        "The selected Android baseline does not contain a version code.");
}

var environmentPath = Environment.GetEnvironmentVariable("GITHUB_ENV");
if (string.IsNullOrWhiteSpace(environmentPath))
{
    throw new InvalidOperationException("GITHUB_ENV is required.");
}

var serverUrl = Environment.GetEnvironmentVariable("GITHUB_SERVER_URL") ?? "https://github.com";
var baselineUrl = baseline.Kind == BaselineKind.Staging
    ? $"{serverUrl.TrimEnd('/')}/{repository}/actions/runs/{baseline.Id}"
    : $"{serverUrl.TrimEnd('/')}/{repository}/releases/tag/{Uri.EscapeDataString(baseline.Id)}";
var environmentVariables = new List<string>
{
    $"BUNDLE_BASE_PATH={bundlePath}",
    $"BUNDLE_BASE_VERSION={version}",
    $"BUNDLE_BASE_SOURCE={baseline.Kind.ToString().ToLowerInvariant()} ({baseline.Timestamp:O})",
    $"BUNDLE_BASE_URL={baselineUrl}",
};
if (platform == Platform.Android)
{
    environmentVariables.Add($"BUNDLE_BASE_VERSION_CODE={versionCode}");
}

await File.AppendAllLinesAsync(environmentPath, environmentVariables);

Console.WriteLine(
    $"Selected {baseline.Kind.ToString().ToLowerInvariant()} {platform} baseline " +
    $"from {baseline.Timestamp:O}.");
Console.WriteLine($"Version: {version}");
Console.WriteLine($"Baseline: {baselineUrl}");
return 0;

static PlatformConfiguration getConfiguration(Platform platform)
{
    return platform switch
    {
        Platform.Android => new(
            "pack-android.yml",
            ["android-staging"],
            "DotNetLab-android-arm64.apk"),
        Platform.Web => new(
            "publish-web.yml",
            ["web-staging", "web-staging-metadata"],
            "DotNetLab-web.zip"),
        Platform.Windows => new(
            "pack-desktop.yml",
            ["windows-staging"],
            "DotNetLab-windows-x64.zip"),
        _ => throw new ArgumentOutOfRangeException(nameof(platform)),
    };
}

static async Task<Baseline?> findStagingBaselineAsync(
    string repository,
    PlatformConfiguration configuration)
{
    var currentCommit = Environment.GetEnvironmentVariable("GITHUB_SHA");
    var artifactNamesByRunId = new Dictionary<string, HashSet<string>>();
    foreach (var artifactName in configuration.ArtifactNames)
    {
        for (var page = 1; ; page++)
        {
            var artifacts = JsonNode.Parse(await runGitHubApiAsync(
                $"repos/{repository}/actions/artifacts" +
                $"?name={Uri.EscapeDataString(artifactName)}&per_page=100&page={page}"))?["artifacts"]?
                .AsArray();
            if (artifacts is null)
            {
                return null;
            }

            foreach (var artifact in artifacts)
            {
                if (artifact?["expired"]?.GetValue<bool>() == true)
                {
                    continue;
                }

                var runId = artifact?["workflow_run"]?["id"]?.GetValue<long>().ToString();
                if (string.IsNullOrWhiteSpace(runId))
                {
                    continue;
                }

                if (!artifactNamesByRunId.TryGetValue(runId, out var artifactNames))
                {
                    artifactNames = new HashSet<string>(StringComparer.Ordinal);
                    artifactNamesByRunId.Add(runId, artifactNames);
                }

                artifactNames.Add(artifactName);
            }

            if (artifacts.Count < 100)
            {
                break;
            }
        }
    }

    Baseline? newest = null;
    foreach (var (runId, artifactNames) in artifactNamesByRunId)
    {
        if (!configuration.ArtifactNames.All(artifactNames.Contains))
        {
            continue;
        }

        var run = JsonNode.Parse(await runGitHubApiAsync(
            $"repos/{repository}/actions/runs/{runId}"));
        if (run is null ||
            run["conclusion"]?.GetValue<string>() != "success" ||
            run["event"]?.GetValue<string>() == "pull_request" ||
            (!string.IsNullOrWhiteSpace(currentCommit) &&
                string.Equals(
                    run["head_sha"]?.GetValue<string>(),
                    currentCommit,
                    StringComparison.Ordinal)) ||
            !string.Equals(
                run["path"]?.GetValue<string>(),
                $".github/workflows/{configuration.Workflow}",
                StringComparison.Ordinal))
        {
            continue;
        }

        var candidate = new Baseline(
            BaselineKind.Staging,
            run["updated_at"]!.GetValue<DateTimeOffset>(),
            runId);
        if (newest is null || candidate.Timestamp > newest.Value.Timestamp)
        {
            newest = candidate;
        }
    }

    return newest;
}

static async Task<Baseline?> findReleaseBaselineAsync(
    string repository,
    PlatformConfiguration configuration)
{
    Baseline? newest = null;
    for (var page = 1; ; page++)
    {
        var releases = JsonNode.Parse(await runGitHubApiAsync(
            $"repos/{repository}/releases?per_page=100&page={page}"))?.AsArray();
        if (releases is null)
        {
            return null;
        }

        foreach (var release in releases)
        {
            if (release?["draft"]?.GetValue<bool>() == true)
            {
                continue;
            }

            var asset = release?["assets"]?.AsArray()
                .FirstOrDefault(candidate =>
                    string.Equals(
                        candidate?["name"]?.GetValue<string>(),
                        configuration.ReleaseAsset,
                        StringComparison.Ordinal));
            if (asset is not null)
            {
                var candidate = new Baseline(
                    BaselineKind.Release,
                    asset["updated_at"]!.GetValue<DateTimeOffset>(),
                    release!["tag_name"]!.GetValue<string>());
                if (newest is null || candidate.Timestamp > newest.Value.Timestamp)
                {
                    newest = candidate;
                }
            }
        }

        if (releases.Count < 100)
        {
            return newest;
        }
    }
}

static string getSingleAndroidPackage(string destination)
{
    var packages = Directory.EnumerateFiles(
        destination,
        "*-Signed.apk",
        SearchOption.AllDirectories);
    return packages.SingleOrDefault()
        ?? throw new InvalidOperationException(
            $"Expected one signed Android APK in the staging artifact, found {packages.Count()}.");
}

static async Task<string> getAndroidVersionCodeAsync(string packagePath)
{
    var androidHome = Environment.GetEnvironmentVariable("ANDROID_HOME");
    if (string.IsNullOrWhiteSpace(androidHome))
    {
        throw new InvalidOperationException(
            "ANDROID_HOME is required to inspect the Android release asset.");
    }

    var executableName = OperatingSystem.IsWindows() ? "aapt.exe" : "aapt";
    var executable = Directory.EnumerateFiles(
            Path.Combine(androidHome, "build-tools"),
            executableName,
            SearchOption.AllDirectories)
        .OrderByDescending(path => Path.GetDirectoryName(path), StringComparer.OrdinalIgnoreCase)
        .FirstOrDefault()
        ?? throw new FileNotFoundException("Could not find aapt in ANDROID_HOME.");

    var startInfo = new ProcessStartInfo(executable)
    {
        RedirectStandardError = true,
        RedirectStandardOutput = true,
        UseShellExecute = false,
    };
    startInfo.ArgumentList.Add("dump");
    startInfo.ArgumentList.Add("badging");
    startInfo.ArgumentList.Add(packagePath);

    using var process = Process.Start(startInfo)
        ?? throw new InvalidOperationException("Failed to start aapt.");
    var outputTask = process.StandardOutput.ReadToEndAsync();
    var errorTask = process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    var output = await outputTask;
    var error = await errorTask;
    if (process.ExitCode != 0)
    {
        throw new InvalidOperationException(
            $"aapt failed with exit code {process.ExitCode}." +
            (string.IsNullOrWhiteSpace(error) ? string.Empty : $"{Environment.NewLine}{error}"));
    }

    var match = Regex.Match(output, @"versionCode='(?<versionCode>\d+)'");
    return match.Success
        ? match.Groups["versionCode"].Value
        : throw new InvalidOperationException(
            $"Could not read the version code from '{packagePath}'.");
}

static async Task<string> runGitHubApiAsync(string endpoint)
{
    return await executeGitHubAsync(true, "api", endpoint);
}

static Task<string> runGitHubAsync(params string[] arguments)
{
    return executeGitHubAsync(false, arguments);
}

static async Task<string> executeGitHubAsync(bool captureOutput, params string[] arguments)
{
    var startInfo = new ProcessStartInfo("gh")
    {
        RedirectStandardError = true,
        RedirectStandardOutput = captureOutput,
        UseShellExecute = false,
    };
    foreach (var argument in arguments)
    {
        startInfo.ArgumentList.Add(argument);
    }

    using var process = Process.Start(startInfo)
        ?? throw new InvalidOperationException("Failed to start the GitHub CLI.");
    var outputTask = captureOutput ? process.StandardOutput.ReadToEndAsync() : Task.FromResult("");
    var errorTask = process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    var output = await outputTask;
    var error = await errorTask;
    if (process.ExitCode != 0)
    {
        throw new InvalidOperationException(
            $"GitHub CLI command failed (exit code {process.ExitCode}): gh {formatArguments(arguments)}" +
            (string.IsNullOrWhiteSpace(error) ? string.Empty : $"{Environment.NewLine}{error}"));
    }

    return output;
}

static string formatArguments(IEnumerable<string> arguments)
{
    return string.Join(
        " ",
        arguments.Select(argument =>
            argument.Any(char.IsWhiteSpace) ? $"\"{argument}\"" : argument));
}

enum Platform
{
    Android,
    Web,
    Windows,
}

enum BaselineKind
{
    Staging,
    Release,
}

readonly record struct PlatformConfiguration(
    string Workflow,
    string[] ArtifactNames,
    string ReleaseAsset);

readonly record struct Baseline(
    BaselineKind Kind,
    DateTimeOffset Timestamp,
    string Id);
