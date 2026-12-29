namespace DotNetLab;

public sealed class DefaultCommandExecutor : ICommandExecutor
{
    public ICommandExecution Begin()
    {
        var workDirDisposable = Directory.CreateDisposableTempSubdirectory(prefix: "dnlab-exec-", out var workDir);
        return new DefaultCommandExecution(workDirDisposable, workDir);
    }
}

public sealed class DefaultCommandExecution(
    IDisposable workDirDisposable,
    DirectoryInfo workDir)
    : ICommandExecution
{
    public async ValueTask DisposeAsync() { workDirDisposable.Dispose(); }

    public async Task<string> AddFileAsync(string fileName, ByteArraySource bytes)
    {
        var fullPath = Path.Join(workDir.FullName, fileName);

        using (var fileStream = File.OpenWrite(fullPath))
        {
            var stream = bytes.OpenRead(out var shouldDispose);
            using var _ = shouldDispose ? stream : null;
            await stream.CopyToAsync(fileStream);
        }

        return fullPath;
    }

    public async Task<CommandResult> RunAsync(string fileName, IEnumerable<string>? arguments = null)
    {
        var fullPath = Path.GetFullPath(path: fileName, basePath: AppContext.BaseDirectory);
        var result = await Process.RunAndCaptureTextAsync(new ProcessStartInfo(fullPath, arguments ?? [])
        {
            WorkingDirectory = workDir.FullName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        return new CommandResult
        {
            ExitCode = result.ExitStatus.ExitCode,
            StandardOutput = result.StandardOutput,
            StandardError = result.StandardError,
        };
    }
}
