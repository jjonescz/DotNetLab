namespace DotNetLab.Lab;

public sealed record CompilerProxyOptions
{
    public bool AssembliesAreAlwaysInDllFormat { get; set; }
    public bool LoadAssembliesFromDisk { get; set; }

    /// <summary>
    /// Used when <see cref="LoadAssembliesFromDisk"/> is set to obtain bytes of built-in assemblies
    /// which are not available as files (e.g., on Android, they are inside the APK's assembly store).
    /// Returning <see langword="default"/> falls back to loading the assembly from disk.
    /// </summary>
    public Func<string, Task<ImmutableArray<byte>>>? BuiltInAssemblyProvider { get; set; }

    public Action<CompilationInput, IServiceProvider>? CompilationInputLogger { get; set; }
}
