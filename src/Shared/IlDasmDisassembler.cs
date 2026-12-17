namespace DotNetLab;

public sealed class IlDasmDisassembler(ICommandExecutor commandExecutor)
{
    public async Task<string> DisassembleAsync(MemoryStream peStream, bool fullIl)
    {
        const string ildasmExecutable = "ildasm";

        await using var execution = commandExecutor.Begin();

        var inputFilePath = await execution.AddFileAsync(
            fileName: "input.dll",
            arg: peStream,
            bytes: s => s.TryGetBuffer(out var buffer) ? buffer : s.ToArray(),
            stream: s => { s.Position = 0; return s; });

        IEnumerable<string> arguments = ["-utf8", inputFilePath];
        var result = await execution.RunAsync(ildasmExecutable, arguments);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"""
                '{ildasmExecutable} {arguments.JoinToString(" ")}' failed with exit code {result.ExitCode}.
                stdout:
                {result.StandardOutput}
                stderr:
                {result.StandardError}
                """);
        }

        var il = result.StandardOutput;

        if (fullIl)
        {
            return il;
        }

        const string startMarker = "// =============== CLASS MEMBERS DECLARATION ===================";
        var startIndex = il.IndexOf(startMarker);
        if (startIndex < 0)
        {
            return il;
        }

        startIndex += startMarker.Length;

        var endIndex = il.IndexOf("// =============================================================", startIndex);
        if (endIndex < 0)
        {
            return il;
        }

        return il[startIndex..endIndex].Trim() + Environment.NewLine;
    }
}
