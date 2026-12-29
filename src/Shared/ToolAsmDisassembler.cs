using System.Runtime.InteropServices;

namespace DotNetLab;

public sealed class ToolAsmDisassembler(ICommandExecutor commandExecutor)
{
    public async Task<string> DisassembleAsync(MemoryStream peStream, ImmutableArray<RefAssembly> references)
    {
        const string crossgenExecutable = "crossgen2";

        await using var execution = commandExecutor.Begin();

        var inputFilePath = await execution.AddFileAsync(
            fileName: "input.dll",
            arg: peStream,
            bytes: static s => s.TryGetBuffer(out var buffer) ? buffer : s.ToArray(),
            stream: static s => { s.Position = 0; return s; });

        List<string> arguments =
        [
            inputFilePath,
            "-o", "output.r2r.dll",
            "--targetos", "linux",
            "--targetarch", "arm64",
            "-O",
            "--parallelism", "1",
            "--codegenopt", "JitDisasm=Add",
        ];

        foreach (var reference in references)
        {
            if (!reference.LoadForExecution)
            {
                continue;
            }

            var referenceFilePath = await execution.AddFileAsync(
                fileName: reference.FileName,
                arg: ImmutableCollectionsMarshal.AsArray(reference.Bytes)!,
                bytes: static b => b,
                stream: static b => new MemoryStream(b));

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

        return result.StandardOutput;
    }
}
