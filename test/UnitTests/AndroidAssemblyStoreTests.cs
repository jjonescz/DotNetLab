using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace DotNetLab;

/// <summary>
/// Validates <see cref="AndroidAssemblyStore"/> against a real built APK.
/// Pass the APK via <c>--test-parameter AndroidApk=path/to/app-Signed.apk</c>,
/// otherwise a Release APK from the repo's <c>artifacts</c> directory is used if present.
/// </summary>
[TestClass]
public sealed class AndroidAssemblyStoreTests
{
    private const string ApkParameterName = "AndroidApk";

    public required TestContext TestContext { get; set; }

    [TestMethod]
    public void ReadsAllAssemblies()
    {
        var apkPath = GetApkPath();
        TestContext.WriteLine($"APK: {apkPath}");

        using var apk = ZipFile.OpenRead(apkPath);
        var stores = apk.Entries.Where(static e =>
            e.FullName.StartsWith("lib/", StringComparison.Ordinal) &&
            (e.Name == "libassembly-store.so" ||
             (e.Name.StartsWith("libassemblies.", StringComparison.Ordinal) && e.Name.EndsWith(".blob.so", StringComparison.Ordinal))))
            .ToArray();
        Assert.IsNotEmpty(stores, "No assembly stores found in the APK. Use a Release APK.");

        var temporaryDirectory = Directory.CreateTempSubdirectory("dotnetlab-assembly-store-");
        try
        {
            foreach (var entry in stores)
            {
                VerifyStore(apkPath, entry, temporaryDirectory.FullName);
            }
        }
        finally
        {
            temporaryDirectory.Delete(recursive: true);
        }
    }

    private void VerifyStore(string apkPath, ZipArchiveEntry entry, string temporaryDirectory)
    {
        var abi = entry.FullName.Split('/')[1];
        var nativeDirectory = Directory.CreateDirectory(Path.Join(temporaryDirectory, abi)).FullName;
        var storePath = Path.Join(nativeDirectory, entry.Name);
        entry.ExtractToFile(storePath);

        // Native libraries are typically extracted on install.
        var extractedStore = AndroidAssemblyStore.Open(nativeDirectory, [], abi);
        Assert.IsNotNull(extractedStore, $"Could not open extracted store '{entry.FullName}'.");

        // But they can also be read directly from an uncompressed APK entry.
        // If the built APK compresses native libraries, repack the same store uncompressed.
        var inApkStore = AndroidAssemblyStore.Open(null, [apkPath], abi);
        if (inApkStore is null)
        {
            var storedApkPath = Path.Join(nativeDirectory, "stored.apk");
            using (var storedApk = ZipFile.Open(storedApkPath, ZipArchiveMode.Create))
            {
                storedApk.CreateEntryFromFile(storePath, entry.FullName, CompressionLevel.NoCompression);
            }

            inApkStore = AndroidAssemblyStore.Open(null, [storedApkPath], abi);
        }

        Assert.IsNotNull(inApkStore, $"Could not open in-APK store '{entry.FullName}'.");

        var names = extractedStore.AssemblyFileNames.ToHashSet(StringComparer.Ordinal);
        foreach (var required in (ReadOnlySpan<string>)["DotNetLab.Compiler.dll", "Microsoft.CodeAnalysis.dll", "Microsoft.CodeAnalysis.CSharp.dll"])
        {
            Assert.Contains(required, names);
        }

        Assert.IsTrue(names.SetEquals(inApkStore.AssemblyFileNames),
            $"Extracted and in-APK assembly indexes differ for '{entry.FullName}'.");

        foreach (var name in names)
        {
            var bytes = extractedStore.TryLoad(name);
            Assert.IsFalse(bytes.IsDefaultOrEmpty, $"Missing bytes for '{name}'.");
            Assert.IsTrue(bytes.AsSpan().SequenceEqual(inApkStore.TryLoad(name).AsSpan()),
                $"Inconsistent bytes for '{name}'.");

            using var pe = new PEReader(bytes);
            var metadata = pe.GetMetadataReader();
            Assert.AreEqual(
                Path.GetFileNameWithoutExtension(name),
                metadata.GetString(metadata.GetAssemblyDefinition().Name),
                $"Unexpected assembly identity in '{name}'.");
        }

        TestContext.WriteLine($"{entry.FullName}: validated {names.Count} assemblies.");
    }

    private string GetApkPath()
    {
        if (TestContext.Properties.TryGetValue(ApkParameterName, out var parameter) &&
            parameter is string { Length: > 0 } explicitPath)
        {
            Assert.IsTrue(File.Exists(explicitPath), $"APK '{explicitPath}' does not exist.");
            return explicitPath;
        }

        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Join(dir.FullName, "DotNetLab.slnx")))
            {
                var androidBin = Path.Join(dir.FullName, "artifacts", "bin", "Android");
                var apk = Directory.Exists(androidBin)
                    ? Directory.EnumerateDirectories(androidBin, "release_*")
                        .SelectMany(static d => Directory.EnumerateFiles(d, "*-Signed.apk"))
                        .MaxBy(File.GetLastWriteTimeUtc)
                    : null;
                if (apk is not null)
                {
                    return apk;
                }

                break;
            }
        }

        Assert.Inconclusive($"No Android Release APK found. Build one or pass '--test-parameter {ApkParameterName}=<path>'.");
        return null!;
    }
}
