using System.Runtime.Versioning;

namespace DotNetLab;

public sealed class WebCommandExecutor : ICommandExecutor
{
    public ICommandExecution Begin() => new WebCommandExecution();
}

[SupportedOSPlatform("browser")]
public sealed class WebCommandExecution : ICommandExecution
{
    public async ValueTask DisposeAsync()
    {
        await WorkerInterop.RemoveAddedFilesAsync();
    }

    public Task<string> AddFileAsync<T>(
        string fileName,
        T arg,
        Func<T, ArraySegment<byte>> bytes,
        Func<T, Stream> stream)
    {
        return WorkerInterop.AddFileAsync(fileName, bytes(arg));
    }

    public async Task<CommandResult> RunAsync(string fileName, IEnumerable<string>? arguments = null)
    {
        var result = await WorkerInterop.RunCommandAsync(fileName, arguments?.ToArray());
        return new()
        {
            ExitCode = result.GetTypeOfProperty("exitCode") == "number" ? result.GetPropertyAsInt32("exitCode") : 0,
            StandardOutput = result.GetPropertyAsString("stdout") ?? string.Empty,
            StandardError = result.GetPropertyAsString("stderr") ?? string.Empty,
        };
    }
}
