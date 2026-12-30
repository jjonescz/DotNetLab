using Microsoft.AspNetCore.Components;

namespace DotNetLab;

public static class RuntimeAssemblies
{
    private static readonly Lazy<ImmutableArray<AssemblyRecipe>> all = new(GetAll);

    private static ImmutableArray<AssemblyRecipe> GetAll()
    {
        var trustedPlatformAssemblies = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))?
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        if (trustedPlatformAssemblies is null)
        {
            return default;
        }

        var frameworkDirectories = new HashSet<string>
        {
            Path.GetDirectoryName(typeof(object).Assembly.Location)!,        // Microsoft.NETCore.App
            Path.GetDirectoryName(typeof(ComponentBase).Assembly.Location)!, // Microsoft.AspNetCore.App
        };

        return trustedPlatformAssemblies
            .Where(path => File.Exists(path) && frameworkDirectories.Any(dir => path.StartsWith(dir, StringComparison.OrdinalIgnoreCase)))
            .SelectAsArray(path => new AssemblyRecipe
            {
                FileName = path,
                Name = Path.GetFileNameWithoutExtension(path),
                Data = new(path, AssemblyDataFormat.Dll),
                LoadForExecution = true,
                Source = "Built-in",
            });
    }

    public static ImmutableArray<AssemblyRecipe> All => all.Value;
}

public interface IRuntimeAssemblyDownloader
{
    Task<NuGetResults> DownloadAsync(ReadOnlyMemory<char> targetFramework);
}
