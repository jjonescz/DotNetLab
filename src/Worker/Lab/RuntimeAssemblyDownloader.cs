using NuGet.Frameworks;

namespace DotNetLab.Lab;

internal sealed class RuntimeAssemblyDownloader(Lazy<NuGetDownloader> nuGetDownloader) : IRuntimeAssemblyDownloader
{
    public async Task<NuGetResults> DownloadAsync(ReadOnlyMemory<char> targetFramework)
    {
        var parsed = NuGetFramework.Parse(targetFramework.ToString());

        if (".NETCoreApp".Equals(parsed.Framework, StringComparison.OrdinalIgnoreCase))
        {
            // e.g., `runtimes/linux-x64/lib/net11.0/*.dll`
            var dllFilter = new SingleLevelNuGetDllFilter("runtimes", 4);
            var versionRange = $"{parsed.Version.Major}.{parsed.Version.Minor}.*-*";
            return await downloadAsync(
                [
                    new NuGetDependency { PackageId = "Microsoft.NETCore.App.Runtime.linux-x64", VersionRange = versionRange },
                    new NuGetDependency { PackageId = "Microsoft.AspNetCore.App.Runtime.linux-x64", VersionRange = versionRange },
                ],
                dllFilter);
        }

        throw new InvalidOperationException($"Unsupported target framework '{targetFramework}' ({parsed}).");

        async Task<NuGetResults> downloadAsync(HashSet<NuGetDependency> dependencies, NuGetDllFilter dllFilter)
        {
            return await nuGetDownloader.Value.DownloadAsync(dependencies, NuGetFramework.AnyFramework, dllFilter, loadForExecution: true);
        }
    }
}
