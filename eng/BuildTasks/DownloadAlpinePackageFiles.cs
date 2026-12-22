using System.Formats.Tar;
using System.IO.Compression;
using Microsoft.Build.Framework;

namespace DotNetLab;

/// <summary>
/// Extracts files from the latest packages in an Alpine Linux repository.
/// Files that already exist at their destination are not downloaded again.
/// </summary>
public sealed class DownloadAlpinePackageFiles : Microsoft.Build.Utilities.Task
{
    /// <summary>
    /// For example, <c>https://dl-cdn.alpinelinux.org/alpine/v3.23/main</c>.
    /// </summary>
    [Required]
    public required string RepositoryUrl { get; set; }

    /// <summary>
    /// Item spec is the path inside the package (symbolic links are followed).
    /// Required metadata: <c>Package</c>, <c>Architecture</c>, <c>DestinationPath</c>.
    /// </summary>
    [Required]
    public required ITaskItem[] Files { get; set; }

    public override bool Execute()
    {
        var missingFiles = Files.Where(f => !File.Exists(f.GetMetadata("DestinationPath"))).ToList();
        if (missingFiles.Count == 0)
        {
            return true;
        }

        using var client = new HttpClient();

        foreach (var architectureGroup in missingFiles.GroupBy(f => f.GetMetadata("Architecture")))
        {
            var architectureUrl = $"{RepositoryUrl.TrimEnd('/')}/{architectureGroup.Key}/";
            var index = ReadEntries(Download(client, architectureUrl + "APKINDEX.tar.gz"));
            var versions = ParseIndex(index["APKINDEX"].Data!);

            foreach (var packageGroup in architectureGroup.GroupBy(f => f.GetMetadata("Package")))
            {
                if (!versions.TryGetValue(packageGroup.Key, out var version))
                {
                    Log.LogError("Package '{0}' not found in '{1}'.", packageGroup.Key, architectureUrl);
                    continue;
                }

                var packageUrl = $"{architectureUrl}{packageGroup.Key}-{version}.apk";
                Log.LogMessage(MessageImportance.High, "Downloading '{0}'.", packageUrl);
                var entries = ReadEntries(Download(client, packageUrl));

                foreach (var file in packageGroup)
                {
                    if (!TryResolveFile(entries, file.ItemSpec, out var data))
                    {
                        Log.LogError("File '{0}' not found in '{1}'.", file.ItemSpec, packageUrl);
                        continue;
                    }

                    var destinationPath = file.GetMetadata("DestinationPath");
                    Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
                    var tempPath = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
                    File.WriteAllBytes(tempPath, data);
                    File.Move(tempPath, destinationPath, overwrite: true);
                }
            }
        }

        return !Log.HasLoggedErrors;
    }

    private static byte[] Download(HttpClient client, string url)
    {
        return client.GetByteArrayAsync(url).GetAwaiter().GetResult();
    }

    private readonly record struct Entry(byte[]? Data, string? LinkTarget);

    /// <summary>
    /// Alpine packages and indexes are concatenated gzip members, each containing a (possibly truncated) tar stream.
    /// </summary>
    private static Dictionary<string, Entry> ReadEntries(byte[] archive)
    {
        var result = new Dictionary<string, Entry>(StringComparer.Ordinal);
        using var gzip = new GZipStream(new MemoryStream(archive), CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        while (tar.GetNextEntry() is { } entry)
        {
            var name = entry.Name.TrimStart('.', '/');
            if (entry.EntryType is TarEntryType.SymbolicLink)
            {
                result[name] = new(Data: null, LinkTarget: entry.LinkName);
            }
            else if (entry.DataStream is { } dataStream)
            {
                using var buffer = new MemoryStream();
                dataStream.CopyTo(buffer);
                result[name] = new(Data: buffer.ToArray(), LinkTarget: null);
            }
        }

        return result;
    }

    private static bool TryResolveFile(Dictionary<string, Entry> entries, string path, out byte[] data)
    {
        for (var i = 0; i < 16 && entries.TryGetValue(path, out var entry); i++)
        {
            if (entry.Data is { } bytes)
            {
                data = bytes;
                return true;
            }

            var target = entry.LinkTarget!;
            path = target.StartsWith('/')
                ? target.TrimStart('/')
                : Path.Join(Path.GetDirectoryName(path), target).Replace('\\', '/');
        }

        data = [];
        return false;
    }

    private static Dictionary<string, string> ParseIndex(byte[] index)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        string? package = null;
        foreach (var line in System.Text.Encoding.UTF8.GetString(index).Split('\n'))
        {
            if (line.StartsWith("P:", StringComparison.Ordinal))
            {
                package = line[2..];
            }
            else if (line.StartsWith("V:", StringComparison.Ordinal) && package != null)
            {
                result[package] = line[2..];
            }
            else if (line.Length == 0)
            {
                package = null;
            }
        }

        return result;
    }
}
