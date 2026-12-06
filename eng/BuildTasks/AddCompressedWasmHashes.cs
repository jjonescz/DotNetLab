using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Build.Framework;

namespace DotNetLab;

public sealed class AddCompressedWasmHashes : Microsoft.Build.Utilities.Task
{
    [Required]
    public required string WebRoot { get; set; }

    [Required]
    public required string ManifestName { get; set; }

    public override bool Execute()
    {
        var manifestPath = Path.Combine(WebRoot, ManifestName);
        var content = File.ReadAllText(manifestPath);
        const string prefix = "self.assetsManifest = ";
        if (!content.StartsWith(prefix, StringComparison.Ordinal))
        {
            Log.LogError("Unexpected service worker assets manifest: '{0}'.", manifestPath);
            return false;
        }

        var manifest = JsonNode.Parse(content[prefix.Length..].TrimEnd(';', ' ', '\r', '\n'))!;
        foreach (var asset in manifest["assets"]!.AsArray())
        {
            var url = asset!["url"]!.GetValue<string>();
            if (url.EndsWith(".wasm", StringComparison.Ordinal))
            {
                var path = Path.Combine(WebRoot, url.Replace('/', Path.DirectorySeparatorChar) + ".gz");
                using var stream = File.OpenRead(path);
                asset["compressedHash"] = $"sha256-{Convert.ToBase64String(SHA256.HashData(stream))}";
            }
        }

        var updatedContent = $"{prefix}{manifest.ToJsonString()}\n;";
        if (content != updatedContent)
        {
            // Break publish hard links so SDK intermediate files are not modified.
            File.Delete(manifestPath);
            File.WriteAllText(manifestPath, updatedContent, new UTF8Encoding(false));
        }

        foreach (var extension in (ReadOnlySpan<string>)[".gz", ".br"])
        {
            var path = manifestPath + extension;
            if (!File.Exists(path))
            {
                continue;
            }

            File.Delete(path);
            using var output = File.Create(path);
            using Stream compressed = extension == ".gz"
                ? new GZipStream(output, CompressionLevel.SmallestSize)
                : new BrotliStream(output, CompressionLevel.SmallestSize);
            var bytes = Encoding.UTF8.GetBytes(updatedContent);
            compressed.Write(bytes);
        }

        return true;
    }
}
