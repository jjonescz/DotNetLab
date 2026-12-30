namespace DotNetLab;

/// <summary>
/// Runs Linux musl executables bundled as <c>lib{name}.so</c> in the app's native library directory
/// (see <c>eng/BundledNativeTools.targets</c>). Android only allows executing files from that directory,
/// and bionic cannot load musl binaries, so they are started via the bundled musl dynamic loader.
/// </summary>
internal sealed class AndroidCommandExecutor(IServiceProvider services) : ICommandExecutor
{
    private const string LoaderFileName = "libmusl.so";

    /// <summary>
    /// Maps sonames needed by the executables to the files in the native library directory
    /// (which must be named <c>lib*.so</c> to be extracted from the APK).
    /// The musl libc soname is resolved by the loader itself.
    /// </summary>
    private static readonly (string Soname, string FileName)[] libraries =
    [
        ("libgcc_s.so.1", "libgcc_s.so"),
        ("libstdc++.so.6", "libstdcxx.so"),
    ];

    private static readonly Lazy<(string NativeLibraryDir, string LibraryPath)> environment = new(CreateEnvironment);

    private readonly DefaultCommandExecutor inner = new(services);

    public ICommandExecution Begin() => new Execution(inner.Begin());

    private static (string NativeLibraryDir, string LibraryPath) CreateEnvironment()
    {
        var context = Android.App.Application.Context;
        var nativeLibraryDir = context.ApplicationInfo?.NativeLibraryDir
            ?? throw new InvalidOperationException("Native library directory is not available.");

        if (!File.Exists(Path.Join(nativeLibraryDir, LoaderFileName)))
        {
            throw new PlatformNotSupportedException($"Native tools are not available for this device's architecture ({System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}).");
        }

        // The code cache is cleared on app updates, which also change the native library directory.
        var libraryPath = Path.Join(context.CodeCacheDir!.AbsolutePath, "musl-lib");
        Directory.CreateDirectory(libraryPath);
        foreach (var (soname, fileName) in libraries)
        {
            var linkPath = Path.Join(libraryPath, soname);
            var target = Path.Join(nativeLibraryDir, fileName);
            if (new FileInfo(linkPath).LinkTarget != target)
            {
                File.Delete(linkPath);
                File.CreateSymbolicLink(linkPath, target);
            }
        }

        return (nativeLibraryDir, libraryPath);
    }

    private sealed class Execution(ICommandExecution inner) : ICommandExecution
    {
        public ValueTask DisposeAsync() => inner.DisposeAsync();

        public Task<string> AddFileAsync(string fileName, ByteArraySource bytes)
        {
            return inner.AddFileAsync(fileName, bytes);
        }

        public Task DeleteFileAsync(string fileName)
        {
            return inner.DeleteFileAsync(fileName);
        }

        public Task<string> ReadFileAsTextAsync(string fileName)
        {
            return inner.ReadFileAsTextAsync(fileName);
        }

        public Task<CommandResult> RunAsync(string fileName, IEnumerable<string>? arguments = null)
        {
            var (nativeLibraryDir, libraryPath) = environment.Value;
            var executable = Path.Join(nativeLibraryDir, $"lib{fileName}.so");
            if (!File.Exists(executable))
            {
                throw new FileNotFoundException($"Native tool '{fileName}' is not bundled with the app.", executable);
            }

            return inner.RunAsync(
                Path.Join(nativeLibraryDir, LoaderFileName),
                ["--library-path", libraryPath, executable, .. arguments ?? []]);
        }
    }
}
