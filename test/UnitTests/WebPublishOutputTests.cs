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

        string[] bundledToolFiles =
        [
            "ildasm",
            "crossgen2",
            "libclrjit_universal_arm64_arm64.so",
            "libjitinterface_arm64.so",
        ];
        foreach (var fileName in bundledToolFiles)
        {
            var matchingAssets = assets.Where(a => a!["url"]!.GetValue<string>() == fileName).ToArray();
            Assert.ContainsSingle(matchingAssets, $"Unexpected manifest entries for '{fileName}'.");
            var filePath = Path.Join(webRoot, fileName);
            Assert.IsTrue(File.Exists(filePath), $"Missing bundled tool file '{fileName}'.");
            using var file = File.OpenRead(filePath);
            Assert.AreEqual(Hash(file), matchingAssets[0]!["hash"]!.GetValue<string>(), $"Hash for '{fileName}'.");
        }

        var publishedWasmFiles = Directory.EnumerateFiles(webRoot, "*.wasm", SearchOption.AllDirectories).ToArray();
        Assert.IsNotEmpty(publishedWasmFiles, "Raw WASM files should be deployed for Cloudflare compression.");
        var precompressedAssets = Directory.EnumerateFiles(webRoot, "*", SearchOption.AllDirectories)
            .Where(path => (path.EndsWith(".gz", StringComparison.Ordinal) ||
                           path.EndsWith(".br", StringComparison.Ordinal)) &&
                           File.Exists(path[..^Path.GetExtension(path).Length]))
            .ToArray();
        Assert.IsEmpty(precompressedAssets, "Precompressed asset siblings should not be deployed.");

        var wasmAssets = assets.Where(static a => a!["url"]!.GetValue<string>().EndsWith(".wasm", StringComparison.Ordinal)).ToArray();
        Assert.IsNotEmpty(wasmAssets, "The manifest must contain WASM assets.");
        foreach (var asset in wasmAssets)
        {
            var url = asset!["url"]!.GetValue<string>();
            var path = Path.Join(webRoot, url.Replace('/', Path.DirectorySeparatorChar));
            Assert.IsTrue(File.Exists(path), $"Missing WASM asset '{url}'.");
            using var file = File.OpenRead(path);
            Assert.AreEqual(Hash(file), asset["hash"]!.GetValue<string>(), $"Hash for '{url}'.");
            Assert.IsNull(asset["compressedHash"], $"Unexpected compressed hash for '{url}'.");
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
