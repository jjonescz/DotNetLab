using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace DotNetLab;

[TestClass]
public sealed class WebPublishOutputTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    public void PublishedAssetsAreReadyForCloudflare()
    {
        var webRoot = Path.Join(GetPublishDirectory(), "wwwroot");
        var manifestPath = Path.Join(webRoot, "service-worker-assets.js");
        Assert.IsTrue(File.Exists(manifestPath), $"Missing manifest '{manifestPath}'.");
        var content = File.ReadAllText(manifestPath);
        const string prefix = "self.assetsManifest = ";
        Assert.StartsWith(prefix, content);
        var manifest = JsonNode.Parse(content[prefix.Length..].TrimEnd(';', ' ', '\r', '\n'));
        Assert.IsNotNull(manifest);
        var assets = manifest["assets"]!.AsArray();
        Assert.ContainsSingle(assets.Where(static a => a!["url"]!.GetValue<string>() == "index.html"));
        Assert.IsTrue(File.Exists(Path.Join(webRoot, "index.html")));
        Assert.IsEmpty(Directory.EnumerateFiles(webRoot, "*.wasm", SearchOption.AllDirectories),
            "Raw WASM files should not be deployed.");

        var wasmAssets = assets.Where(static a => a!["url"]!.GetValue<string>().EndsWith(".wasm", StringComparison.Ordinal)).ToArray();
        Assert.IsNotEmpty(wasmAssets, "The manifest must contain WASM assets.");
        foreach (var asset in wasmAssets)
        {
            var url = asset!["url"]!.GetValue<string>();
            var path = Path.Join(webRoot, url.Replace('/', Path.DirectorySeparatorChar) + ".gz");
            Assert.IsTrue(File.Exists(path), $"Missing compressed asset '{url}.gz'.");
            using var file = File.OpenRead(path);
            Assert.AreEqual(Hash(file), asset["compressedHash"]?.GetValue<string>(), $"Compressed hash for '{url}'.");
            file.Position = 0;
            using var decompressed = new GZipStream(file, CompressionMode.Decompress);
            Assert.AreEqual(asset["hash"]!.GetValue<string>(), Hash(decompressed), $"Uncompressed hash for '{url}'.");
        }

        foreach (var extension in (ReadOnlySpan<string>)[".gz", ".br"])
        {
            var path = manifestPath + extension;
            if (!File.Exists(path))
            {
                continue;
            }

            using var file = File.OpenRead(path);
            using Stream decompressed = extension == ".gz"
                ? new GZipStream(file, CompressionMode.Decompress)
                : new BrotliStream(file, CompressionMode.Decompress);
            using var reader = new StreamReader(decompressed);
            Assert.AreEqual(content, reader.ReadToEnd(), $"Stale compressed manifest '{path}'.");
        }

        TestContext.WriteLine($"Validated {wasmAssets.Length} WASM assets in '{webRoot}'.");
    }

    private string GetPublishDirectory()
    {
        if (TestContext.Properties.TryGetValue("WebPublishOutput", out var parameter) &&
            parameter is string { Length: > 0 } explicitPath)
        {
            Assert.IsTrue(Directory.Exists(explicitPath), $"Publish directory '{explicitPath}' does not exist.");
            return explicitPath;
        }

        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Join(directory.FullName, "DotNetLab.slnx")))
            {
                var publishDirectory = Path.Join(directory.FullName, "artifacts", "publish", "WebAssembly", "release");
                if (Directory.Exists(publishDirectory))
                {
                    return publishDirectory;
                }

                break;
            }
        }

        Assert.Inconclusive("No WebAssembly publish output found. Run 'dotnet publish src/WebAssembly' or pass '--test-parameter WebPublishOutput=<path>'.");
        return null!;
    }

    private static string Hash(Stream stream) => $"sha256-{Convert.ToBase64String(SHA256.HashData(stream))}";
}
