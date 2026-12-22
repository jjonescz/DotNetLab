namespace DotNetLab;

public interface ICommandExecutor
{
    ICommandExecution Begin();
}

public interface ICommandExecution : IAsyncDisposable
{
    /// <returns>
    /// Full path to the file in the execution environment.
    /// </returns>
    Task<string> AddFileAsync<T>(
        string fileName,
        T arg,
        Func<T, ArraySegment<byte>> bytes,
        Func<T, Stream> stream);

    /// <param name="fileName">
    /// Relative to app output/deployment/wwwroot directory.
    /// </param>
    Task<CommandResult> RunAsync(string fileName, IEnumerable<string>? arguments = null);
}

public sealed class CommandResult
{
    public required int ExitCode { get; init; }
    public required string StandardOutput { get; init; }
    public required string StandardError { get; init; }
}
