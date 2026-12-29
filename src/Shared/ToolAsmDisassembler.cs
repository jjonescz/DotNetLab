using Microsoft.Extensions.Logging;

namespace DotNetLab;

public sealed class ToolAsmDisassembler(
    ILogger<ToolAsmDisassembler> logger,
    ICommandExecutor commandExecutor)
{
    public async Task<string> DisassembleAsync(MemoryStream peStream, ImmutableArray<AssemblyRecipe> references)
    {
        const string crossgenExecutable = "crossgen2";
        const string outputFile = "output.asm";

        await using var execution = commandExecutor.Begin();

        var inputFilePath = await execution.AddFileAsync("input.dll", new(peStream));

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

        foreach (var reference in RuntimeAssemblies.All.Concat(references))
        {
            if (!reference.LoadForExecution)
            {
                continue;
            }

            Debug.Assert(reference.Data.Format == AssemblyDataFormat.Dll);
            var referenceFilePath = await execution.AddFileAsync(reference.FileName, reference.Data.Bytes);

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
}
