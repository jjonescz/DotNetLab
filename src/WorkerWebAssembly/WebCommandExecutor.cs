using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Frozen;
using System.Runtime.Versioning;

namespace DotNetLab;

[SupportedOSPlatform("browser")]
public sealed class WebCommandExecutor(IServiceProvider services) : ICommandExecutor
{
    public ICommandExecution Begin() => services.GetRequiredService<WebCommandExecution>();
}

[SupportedOSPlatform("browser")]
public sealed class WebCommandExecution(
    ILogger<WebCommandExecution> logger,
    WebCommandExecutorOptions options)
    : ICommandExecution
{
    public async ValueTask DisposeAsync()
    {
        await WebAssemblyInterop.InitializeAsync;
        await WebAssemblyInterop.RemoveAddedFilesAsync();
    }

    public async Task<string> AddFileAsync(string fileName, ByteArraySource bytes)
    {
        await WebAssemblyInterop.InitializeAsync;
        return await WebAssemblyInterop.AddFileAsync(fileName, bytes.LoadArraySegment());
    }

    public async Task DeleteFileAsync(string fileName)
    {
        await WebAssemblyInterop.InitializeAsync;
        await WebAssemblyInterop.DeleteFileAsync(fileName);
    }

    public async Task<string> ReadFileAsTextAsync(string fileName)
    {
        await WebAssemblyInterop.InitializeAsync;
        return await WebAssemblyInterop.ReadFileAsTextAsync(fileName);
    }

    public async Task<CommandResult> RunAsync(string fileName, IEnumerable<string>? arguments = null)
    {
        await WebAssemblyInterop.InitializeAsync;
        var files = options.GetFiles(fileName);

        logger.LogDebug("Running command: {FileName} {Arguments}", fileName, arguments ?? []);

        var result = await WebAssemblyInterop.RunCommandAsync(
            fileName,
            arguments?.ToArray(),
            files.FileNames,
            files.FileSizes);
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

    private readonly FrozenDictionary<string, BundledFile[]> filesByExecutable;

    private WebCommandExecutorOptions(FrozenDictionary<string, BundledFile[]> filesByExecutable) =>
        this.filesByExecutable = filesByExecutable;

    public static WebCommandExecutorOptions FromAssembly(Assembly assembly)
    {
        var files = assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(static a => a.Key.StartsWith(BundledFileSizeArgumentPrefix, StringComparison.Ordinal))
            .Select(static a => (
                FileName: a.Key[BundledFileSizeArgumentPrefix.Length..],
                EncodedSize: a.Value ?? throw new InvalidOperationException(
                    $"Assembly metadata '{a.Key}' must have a value.")));
        return new(CreateFilesByExecutable(files));
    }

    public static WebCommandExecutorOptions FromWorkerArguments(IEnumerable<string> arguments)
    {
        var files = arguments
            .Where(static a => a.StartsWith(BundledFileSizeArgumentPrefix, StringComparison.Ordinal))
            .Select(static a =>
            {
                var separatorIndex = a.IndexOf('=');
                if (separatorIndex < 0)
                {
                    throw new FormatException($"Invalid bundled file argument '{a}'.");
                }

                return (
                    FileName: a[BundledFileSizeArgumentPrefix.Length..separatorIndex],
                    EncodedSize: a[(separatorIndex + 1)..]);
            });
        return new(CreateFilesByExecutable(files));
    }

    public (string[] FileNames, int[] FileSizes) GetFiles(string executable)
    {
        if (!filesByExecutable.TryGetValue(executable, out var files))
        {
            return ([], []);
        }

        return (
            files.Select(static f => f.FileName).ToArray(),
            files.Select(static f => f.FileSize).ToArray());
    }

    public IEnumerable<string> ToWorkerArguments() =>
        filesByExecutable
            .SelectMany(static pair => pair.Value)
            .Select(static file =>
                FormattableString.Invariant(
                    $"{BundledFileSizeArgumentPrefix}{file.FileName}={file.Executable}|{file.FileSize}"));

    private static FrozenDictionary<string, BundledFile[]> CreateFilesByExecutable(
        IEnumerable<(string FileName, string EncodedSize)> files)
    {
        return files
            .Select(static file =>
            {
                var separatorIndex = file.EncodedSize.IndexOf('|');
                var executable = separatorIndex < 0
                    ? file.FileName
                    : file.EncodedSize[..separatorIndex];
                var encodedSize = separatorIndex < 0
                    ? file.EncodedSize
                    : file.EncodedSize[(separatorIndex + 1)..];
                return new BundledFile(
                    file.FileName,
                    executable,
                    int.Parse(encodedSize, CultureInfo.InvariantCulture));
            })
            .GroupBy(static file => file.Executable, StringComparer.Ordinal)
            .ToFrozenDictionary(
                static group => group.Key,
                static group => group.ToArray(),
                StringComparer.Ordinal);
    }

    private sealed record BundledFile(string FileName, string Executable, int FileSize);
}
