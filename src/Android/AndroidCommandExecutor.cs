using Dalvik.SystemInterop;

namespace DotNetLab;

/// <summary>
/// Runs Linux musl executables bundled as <c>lib{name}.so</c> in the app's native library directory
/// (see <c>eng/IlDasm.targets</c>). Android only allows executing files from that directory,
/// and bionic cannot load musl binaries, so they are started via the bundled musl dynamic loader.
/// </summary>
internal sealed class AndroidCommandExecutor : ICommandExecutor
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

    private static readonly Lazy<(string LoaderPath, string LibraryPath)> environment = new(CreateEnvironment);

    private readonly DefaultCommandExecutor inner = new();

    public ICommandExecution Begin() => new Execution(inner.Begin());

    private static (string LoaderPath, string LibraryPath) CreateEnvironment()
    {
        var context = Android.App.Application.Context;
        var loaderPath = FindNativeLibrary(context, LoaderFileName)
            ?? throw new PlatformNotSupportedException($"Native tools are not available for this device's architecture ({System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}).");

        // The code cache is cleared on app updates, which also change the native library directory.
        var libraryPath = Path.Join(context.CodeCacheDir!.AbsolutePath, "musl-lib");
        Directory.CreateDirectory(libraryPath);
        foreach (var (soname, fileName) in libraries)
        {
            var linkPath = Path.Join(libraryPath, soname);
            var target = FindNativeLibrary(context, fileName)
                ?? throw new FileNotFoundException($"Native library '{fileName}' is not bundled with the app.", fileName);
            if (new FileInfo(linkPath).LinkTarget != target)
            {
                File.Delete(linkPath);
                File.CreateSymbolicLink(linkPath, target);
            }
        }

        return (loaderPath, libraryPath);
    }

    private static string? FindNativeLibrary(Android.Content.Context context, string fileName)
    {
        if (context.ClassLoader is BaseDexClassLoader classLoader)
        {
            var libraryName = Path.GetFileNameWithoutExtension(fileName);
            if (libraryName.StartsWith("lib", StringComparison.Ordinal))
            {
                libraryName = libraryName[3..];
            }

            if (classLoader.FindLibrary(libraryName) is { Length: > 0 } path &&
                File.Exists(path))
            {
                return path;
            }
        }

        if (context.ApplicationInfo?.NativeLibraryDir is { } nativeLibraryDir)
        {
            var path = Path.Join(nativeLibraryDir, fileName);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    private sealed class Execution(ICommandExecution inner) : ICommandExecution
    {
        public ValueTask DisposeAsync() => inner.DisposeAsync();

        public Task<string> AddFileAsync<T>(
            string fileName,
            T arg,
            Func<T, ArraySegment<byte>> bytes,
            Func<T, Stream> stream)
        {
            return inner.AddFileAsync(fileName, arg, bytes, stream);
        }

        public Task<CommandResult> RunAsync(string fileName, IEnumerable<string>? arguments = null)
        {
            var (loaderPath, libraryPath) = environment.Value;
            var executableFileName = $"lib{fileName}.so";
            var executable = FindNativeLibrary(Android.App.Application.Context, executableFileName)
                ?? throw new FileNotFoundException($"Native tool '{fileName}' is not bundled with the app.", executableFileName);

            return inner.RunAsync(
                loaderPath,
                ["--library-path", libraryPath, executable, .. arguments ?? []]);
        }
    }
}
