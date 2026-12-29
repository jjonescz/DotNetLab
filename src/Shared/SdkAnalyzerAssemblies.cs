namespace DotNetLab;

public static class SdkAnalyzerAssemblies
{
    public const string Prefix = "analyzer:";
    private static readonly Lazy<ImmutableArray<AssemblyRecipe>> all = new(GetAll);

    public static ImmutableArray<AssemblyRecipe> All => all.Value;

    private static ImmutableArray<AssemblyRecipe> GetAll()
    {
        var names = typeof(RefAssemblies).Assembly.GetManifestResourceNames();
        var builder = ImmutableArray.CreateBuilder<AssemblyRecipe>(names.Length);

        foreach (var name in names)
        {
            if (!name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var assemblyName = name[Prefix.Length..];

            builder.Add(new()
            {
                Name = assemblyName,
                FileName = assemblyName + ".dll",
                Data = new(new EmbeddedResource(name, typeof(RefAssemblies).Assembly), AssemblyDataFormat.Dll),
                Source = "Built-in",
                LoadForExecution = false,
            });
        }

        return builder.DrainToImmutable();
    }
}
