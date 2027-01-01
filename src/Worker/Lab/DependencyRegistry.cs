namespace DotNetLab.Lab;

/// <summary>
/// Decides which DLLs are loaded (e.g., the built-in Roslyn DLLs
/// or the user-specified version downloaded from NuGet).
/// </summary>
/// <remarks>
/// This class does not do the actual loading.
/// Instead it's consulted by <see cref="CompilerProxy"/>
/// when it needs to load compiler DLLs or referenced DLLs.
/// </remarks>
internal sealed class DependencyRegistry
{
    private readonly Lock guard = new();
    private readonly Dictionary<object, Func<Task<ImmutableArray<AssemblyRecipe>>>> dependencies = new();

    /// <summary>
    /// Can be used to detect changes.
    /// </summary>
    public int Iteration { get; private set; }

    public bool IsEmpty => dependencies.Count == 0;

    public async IAsyncEnumerable<AssemblyRecipe> GetAssembliesAsync()
    {
        Func<Task<ImmutableArray<AssemblyRecipe>>>[] values;
        lock (guard)
        {
            values = dependencies.Values.ToArray();
        }

        foreach (var group in values)
        {
            foreach (var assembly in await group())
            {
                yield return assembly;
            }
        }
    }

    public void Set(object key, Func<Task<ImmutableArray<AssemblyRecipe>>> group)
    {
        lock (guard)
        {
            dependencies[key] = group;
            Iteration++;
        }
    }

    public void Remove(object key)
    {
        lock (guard)
        {
            if (dependencies.Remove(key))
            {
                Iteration++;
            }
        }
    }
}
