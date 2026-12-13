namespace DotNetLab;

public sealed class IlDasmDisassembler(ICommandExecutor commandExecutor)
{
    public async Task<string> DisassembleAsync(MemoryStream peStream, bool fullIl)
    {
        const string ildasmExecutable = "ildasm";

        using var _ = Directory.CreateDisposableTempSubdirectory(prefix: "dnlab-dll-", out var tempDir);

        var inputFilePath = Path.Join(tempDir.FullName, "input.dll");
        using (var dllFile = File.OpenWrite(inputFilePath))
        {
            peStream.Position = 0;
            await peStream.CopyToAsync(dllFile);
        }

        var outputFilePath = Path.Join(tempDir.FullName, "output.il");
        var result = await commandExecutor.RunAsync(ildasmExecutable, ["-utf8", $"-out={outputFilePath}", inputFilePath]);

        if (result.ExitStatus.ExitCode != 0)
        {
            throw new InvalidOperationException($"""
                {ildasmExecutable} failed with exit code {result.ExitStatus.ExitCode}.
                stdout:
                {result.StandardOutput}
                stderr:
                {result.StandardError}
                """);
        }

        var il = await File.ReadAllTextAsync(outputFilePath);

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
