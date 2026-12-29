using System.Runtime.InteropServices;

namespace DotNetLab;

public static class RefAssemblies
{
    private const string documentationResourcePrefix = "doc:";

    private static readonly Assembly[] documentationAssemblies =
    [
        typeof(SharedMicrosoftDocumentation).Assembly,
        typeof(SharedRuntimeDocumentation).Assembly,
        typeof(SharedSystemDocumentation).Assembly,
    ];

    private static readonly Lazy<ImmutableArray<AssemblyRecipe>> all = new(GetAll);

    private static ImmutableArray<AssemblyRecipe> GetAll()
    {
        var assembly = typeof(RefAssemblies).Assembly;
        var names = assembly.GetManifestResourceNames();
        var documentationResources = documentationAssemblies
            .SelectMany(static resourceAssembly => resourceAssembly
                .GetManifestResourceNames()
                .Select(resourceName => (ResourceName: resourceName, ResourceAssembly: resourceAssembly)))
            .ToDictionary(
                static resource => resource.ResourceName,
                static resource => resource.ResourceAssembly,
                StringComparer.Ordinal);
        var builder = ImmutableArray.CreateBuilder<AssemblyRecipe>(names.Length);

        foreach (var name in names)
        {
            if (name.StartsWith(SdkAnalyzerAssemblies.Prefix, StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith(documentationResourcePrefix, StringComparison.OrdinalIgnoreCase))
            {
                // Skip analyzers and documentation, they are loaded separately.
                continue;
            }

            string documentationResourceName = documentationResourcePrefix + name;
            documentationResources.TryGetValue(documentationResourceName, out var documentationResourceAssembly);

            builder.Add(new()
            {
                Name = name,
                FileName = name + ".dll",
                Data = new(new EmbeddedResource(name, assembly), AssemblyDataFormat.Dll),
                Documentation = documentationResourceAssembly is not null
                    ? new(new EmbeddedResource(documentationResourceName, documentationResourceAssembly))
                    : null,
                Source = "Built-in",
                LoadForExecution = false,
            });
        }

        return builder.DrainToImmutable();
    }

    public static ImmutableArray<AssemblyRecipe> All => all.Value;

    /// <returns>
    /// TFM like <c>net10.0</c>.
    /// </returns>
    public static string CurrentTargetFramework
    {
        get
        {
            return field ??= compute();

            static string compute()
            {
                var parts = RuntimeInformation.FrameworkDescription.Split(' ', 2);
                var versions = parts[1].Split('.');
                return $"net{versions[0]}.{versions[1]}";
            }
        }
    }
}

public interface IRefAssemblyDownloader
{
    Task<NuGetResults> DownloadAsync(ReadOnlyMemory<char> targetFramework);
}
