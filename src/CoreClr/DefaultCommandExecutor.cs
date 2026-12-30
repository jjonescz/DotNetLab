using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DotNetLab;

public sealed class DefaultCommandExecutor(IServiceProvider services) : ICommandExecutor
{
    public ICommandExecution Begin()
    {
        var workDirDisposable = Directory.CreateDisposableTempSubdirectory(prefix: "dnlab-exec-", out var workDir);
        return ActivatorUtilities.CreateInstance<DefaultCommandExecution>(services, [workDirDisposable, workDir]);
    }
}

public sealed class DefaultCommandExecution(
    ILogger<DefaultCommandExecution> logger,
    IDisposable workDirDisposable,
    DirectoryInfo workDir)
    : ICommandExecution
{
    public async ValueTask DisposeAsync() { workDirDisposable.Dispose(); }

    public async Task<string> AddFileAsync(string fileName, ByteArraySource bytes)
    {
        if (bytes.TryGetFilePath() is { } filePath)
        {
            return filePath;
        }

        var fullPath = Path.Join(workDir.FullName, fileName);

        using (var fileStream = File.OpenWrite(fullPath))
        {
            var stream = bytes.OpenRead(out var shouldDispose);
            using var _ = shouldDispose ? stream : null;
            await stream.CopyToAsync(fileStream);
        }

        return fullPath;
    }

    public Task DeleteFileAsync(string fileName)
    {
        var fullPath = Path.Join(workDir.FullName, fileName);
        File.Delete(fullPath);
        return Task.CompletedTask;
    }

    public Task<string> ReadFileAsTextAsync(string fileName)
    {
        var fullPath = Path.Join(workDir.FullName, fileName);
        return File.ReadAllTextAsync(fullPath);
    }

    public async Task<CommandResult> RunAsync(string fileName, IEnumerable<string>? arguments = null)
    {
        logger.LogDebug("Running command in {WorkDir}: {FileName} {Arguments}", workDir.FullName, fileName, arguments ?? []);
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
