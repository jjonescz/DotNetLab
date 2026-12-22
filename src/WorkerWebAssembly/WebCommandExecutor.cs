using System.Collections.Frozen;
using System.Runtime.Versioning;

namespace DotNetLab;

[SupportedOSPlatform("browser")]
public sealed class WebCommandExecutor(WebCommandExecutorOptions options) : ICommandExecutor
{
    public ICommandExecution Begin() => new WebCommandExecution(options);
}

[SupportedOSPlatform("browser")]
public sealed class WebCommandExecution(WebCommandExecutorOptions options) : ICommandExecution
{
    public async ValueTask DisposeAsync()
    {
        await WebAssemblyInterop.InitializeAsync;
        await WebAssemblyInterop.RemoveAddedFilesAsync();
    }

    public async Task<string> AddFileAsync<T>(
        string fileName,
        T arg,
        Func<T, ArraySegment<byte>> bytes,
        Func<T, Stream> stream)
    {
        await WebAssemblyInterop.InitializeAsync;
        return await WebAssemblyInterop.AddFileAsync(fileName, bytes(arg));
    }

    public async Task<CommandResult> RunAsync(string fileName, IEnumerable<string>? arguments = null)
    {
        await WebAssemblyInterop.InitializeAsync;
        var exactUncompressedByteLength = options.GetFileSize(fileName);
        var result = await WebAssemblyInterop.RunCommandAsync(
            fileName,
            arguments?.ToArray(),
            exactUncompressedByteLength);
        return new()
        {
            ExitCode = result.GetTypeOfProperty("exitCode") == "number" ? result.GetPropertyAsInt32("exitCode") : 0,
            StandardOutput = result.GetPropertyAsString("stdout") ?? string.Empty,
            StandardError = result.GetPropertyAsString("stderr") ?? string.Empty,
        };
    }
}

public sealed class WebCommandExecutorOptions
{
    private const string BundledFileSizeArgumentPrefix = "BundledFileSize.";

    private readonly FrozenDictionary<string, int> fileSizes;

    private WebCommandExecutorOptions(FrozenDictionary<string, int> fileSizes) => this.fileSizes = fileSizes;

    public static WebCommandExecutorOptions FromAssembly(Assembly assembly)
    {
        var fileSizes = assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(static a => a.Key.StartsWith(BundledFileSizeArgumentPrefix, StringComparison.Ordinal))
            .ToFrozenDictionary(
                static a => a.Key[BundledFileSizeArgumentPrefix.Length..],
                static a => int.Parse(a.Value!, CultureInfo.InvariantCulture));
        return new(fileSizes);
    }

    public static WebCommandExecutorOptions FromWorkerArguments(IEnumerable<string> arguments)
    {
        var fileSizes = arguments
            .Where(static a => a.StartsWith(BundledFileSizeArgumentPrefix, StringComparison.Ordinal))
            .Select(static a => a.Split('=', 2))
            .ToFrozenDictionary(
                static a => a[0][BundledFileSizeArgumentPrefix.Length..],
                static a => int.Parse(a[1], CultureInfo.InvariantCulture));
        return new(fileSizes);
    }

    public int? GetFileSize(string fileName) => fileSizes.TryGetValue(fileName, out var fileSize)
        ? fileSize
        : null;

    public IEnumerable<string> ToWorkerArguments() =>
        fileSizes.Select(static pair =>
            FormattableString.Invariant($"{BundledFileSizeArgumentPrefix}{pair.Key}={pair.Value}"));
}
