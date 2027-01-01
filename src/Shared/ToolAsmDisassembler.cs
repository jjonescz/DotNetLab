using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;

namespace DotNetLab;

public sealed class ToolAsmDisassembler(
    ILogger<ToolAsmDisassembler> logger,
    ICommandExecutor commandExecutor,
    IRuntimeAssemblyDownloader runtimeAssemblyDownloader)
{
    public async Task<string> DisassembleAsync(MemoryStream peStream, ImmutableArray<AssemblyRecipe> references)
    {
        const string crossgenExecutable = "crossgen2";
        const string outputFile = "output.asm";

        // Start downloading runtime assemblies in parallel.
        var runtimeAssemblies = GetRuntimeAssembliesAsync();

        await using var execution = commandExecutor.Begin();

        var inputFilePath = await execution.AddFileAsync("input.dll", new(peStream));

        // Delete the output file, otherwise crossgen would append to it.
        await execution.DeleteFileAsync(outputFile);

        List<string> arguments =
        [
            inputFilePath,
            "-o", "output.r2r.dll",
            "--targetos", "linux",
            "--targetarch", "arm64",
            "-O",
            "--parallelism", "1",
            "--codegenopt", "JitDisasm=*",
            "--codegenopt", $"JitStdOutFile={outputFile}",
        ];

        foreach (var reference in (await runtimeAssemblies)
            .Concat(references)
            .Where(static reference => reference.LoadForExecution)
            .DistinctBy(static reference => reference.Name, StringComparer.OrdinalIgnoreCase))
        {
            Debug.Assert(reference.Data.Format == AssemblyDataFormat.Dll);
            var referenceFilePath = await execution.AddFileAsync(
                Path.GetFileName(reference.FileName),
                reference.Data.Bytes);

            arguments.Add("-r");
            arguments.Add(referenceFilePath);
        }

        var result = await execution.RunAsync(crossgenExecutable, arguments);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"""
                '{crossgenExecutable} {arguments.JoinToString(" ")}' failed with exit code {result.ExitCode}.
                stdout:
                {result.StandardOutput}
                stderr:
                {result.StandardError}
                """);
        }

        logger.LogDebug("Stdout:\n{Stdout}\nStderr:\n{Stderr}", result.StandardOutput, result.StandardError);

        return await execution.ReadFileAsTextAsync(outputFile);
    }

    private async Task<ImmutableArray<AssemblyRecipe>> GetRuntimeAssembliesAsync()
    {
        if (RuntimeAssemblies.All is { IsDefault: false } builtIn)
        {
            return builtIn;
        }

        var targetFramework = RuntimeInformation.CurrentTargetFramework.AsMemory();
        var result = await runtimeAssemblyDownloader.DownloadAsync(targetFramework);
        return result.Assemblies;
    }
}
