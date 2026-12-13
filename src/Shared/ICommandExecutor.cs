namespace DotNetLab;

public interface ICommandExecutor
{
    /// <param name="fileName">
    /// Relative to app output/deployment/wwwroot directory.
    /// </param>
    Task<ProcessTextOutput> RunAsync(string fileName, IEnumerable<string>? arguments = null);
}
