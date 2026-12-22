#!/usr/bin/env dotnet

using System.IO.Compression;

const double MaximumPercentageChange = 1.0;

if (args.Length is < 3 or > 4 || args.Take(3).Any(string.IsNullOrWhiteSpace))
{
    Console.Error.WriteLine(
        "Usage: check-bundle-size.cs <platform> <base-path> <current-path> [search-pattern]");
    return 1;
}

var platform = args[0];
var searchPattern = args.Length == 4 ? args[3] : "*";
var baseline = measure(args[1], searchPattern);
var current = measure(args[2], searchPattern);
var delta = current.Bytes - baseline.Bytes;
var percentageChange = baseline.Bytes == 0
    ? (double?)null
    : 100d * delta / baseline.Bytes;
var deltaPercent = percentageChange is null
    ? "n/a"
    : $"{percentageChange:+0.0000;-0.0000;0.0000}%";
var changed = percentageChange is null
    ? delta != 0
    : Math.Abs(percentageChange.Value) >= MaximumPercentageChange;
var deltaText = $"{delta:+#,#;-#,#;0}";
var baselineSource = Environment.GetEnvironmentVariable("BUNDLE_BASE_SOURCE");
var baselineLabel = string.IsNullOrWhiteSpace(baselineSource)
    ? "Base"
    : $"Base ({baselineSource})";
var baselineUrl = Environment.GetEnvironmentVariable("BUNDLE_BASE_URL");
var linkedBaselineLabel = string.IsNullOrWhiteSpace(baselineUrl)
    ? baselineLabel
    : $"[{baselineLabel}]({baselineUrl})";

Console.WriteLine(
    $"{platform}: {formatBytes(baseline.Bytes)} -> {formatBytes(current.Bytes)} " +
    $"({deltaText} bytes, {deltaPercent}; threshold ±{MaximumPercentageChange:0.0000}%)");

var summaryPath = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
if (!string.IsNullOrWhiteSpace(summaryPath))
{
    await File.AppendAllTextAsync(
        summaryPath,
        $"""
        ## {platform} bundle size

        | | Files | Size |
        | --- | ---: | ---: |
        | {linkedBaselineLabel} | {baseline.FileCount:N0} | {formatBytes(baseline.Bytes)} |
        | Current | {current.FileCount:N0} | {formatBytes(current.Bytes)} |
        | Change | — | {deltaText} bytes ({deltaPercent}) |
        | Threshold | — | ±{MaximumPercentageChange:0.0000}% |

        """);
}

if (changed)
{
    Console.Error.WriteLine(
        $"::error title={platform} bundle size changed beyond threshold::The bundle size changed " +
        $"from {formatBytes(baseline.Bytes)} to {formatBytes(current.Bytes)} " +
        $"({deltaPercent}), exceeding the ±{MaximumPercentageChange:0.0000}% threshold.");
    return 1;
}

return 0;

static BundleSize measure(string path, string searchPattern)
{
    if (File.Exists(path))
    {
        return measureFile(path);
    }

    if (!Directory.Exists(path))
    {
        throw new DirectoryNotFoundException($"Bundle path '{path}' does not exist.");
    }

    var files = Directory
        .EnumerateFiles(path, searchPattern, SearchOption.AllDirectories)
        .Select(measureFile)
        .ToArray();
    if (files.Length == 0)
    {
        throw new InvalidOperationException(
            $"No files matching '{searchPattern}' were found under '{path}'.");
    }

    return new BundleSize(
        files.Sum(file => file.FileCount),
        checked(files.Sum(file => file.Bytes)));
}

static BundleSize measureFile(string path)
{
    if (string.Equals(Path.GetExtension(path), ".apk", StringComparison.OrdinalIgnoreCase))
    {
        using var archive = ZipFile.OpenRead(path);
        // PR builds use a debug key, so signature entries cannot be compared with production APKs.
        var entries = archive.Entries
            .Where(entry =>
                !entry.FullName.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase) &&
                entry.Name.Length > 0)
            .Select(entry => entry.CompressedLength)
            .ToArray();

        return new BundleSize(entries.Length, checked(entries.Sum()));
    }

    return new BundleSize(1, new FileInfo(path).Length);
}

static string formatBytes(long bytes)
{
    var text = bytes.ToString("N0", CultureInfo.InvariantCulture);
    var mebibytes = bytes / 1024d / 1024d;
    return $"{text} bytes ({mebibytes.ToString("N2", CultureInfo.InvariantCulture)} MiB)";
}

readonly record struct BundleSize(int FileCount, long Bytes);
