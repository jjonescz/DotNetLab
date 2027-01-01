namespace DotNetLab;

public interface ICommandExecutor
{
    ICommandExecution Begin();
}

public interface ICommandExecution : IAsyncDisposable
{
    /// <param name="fileName">
    /// Path relative to the execution environment.
    /// </param>
    /// <returns>
    /// Full path to the file in the execution environment.
    /// </returns>
    Task<string> AddFileAsync(string fileName, ByteArraySource bytes);

    /// <param name="fileName">
    /// Path relative to the execution environment.
    /// </param>
    Task DeleteFileAsync(string fileName);

    /// <param name="fileName">
    /// Path relative to the execution environment.
    /// </param>
    Task<string> ReadFileAsTextAsync(string fileName);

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
