using System.Runtime.Versioning;

namespace DotNetLab;

[SupportedOSPlatform("browser")]
public sealed class WebCommandExecutor : ICommandExecutor
{
    public ICommandExecution Begin() => new WebCommandExecution();
}

[SupportedOSPlatform("browser")]
public sealed class WebCommandExecution : ICommandExecution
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
        var result = await WebAssemblyInterop.RunCommandAsync(fileName, arguments?.ToArray());
        return new()
        {
            ExitCode = result.GetTypeOfProperty("exitCode") == "number" ? result.GetPropertyAsInt32("exitCode") : 0,
            StandardOutput = result.GetPropertyAsString("stdout") ?? string.Empty,
            StandardError = result.GetPropertyAsString("stderr") ?? string.Empty,
        };
    }
}
