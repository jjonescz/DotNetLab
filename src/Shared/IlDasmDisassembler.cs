namespace DotNetLab;

public sealed class IlDasmDisassembler(ICommandExecutor commandExecutor)
{
    public async Task<string> DisassembleAsync(
        MemoryStream peStream,
        bool fullIl,
        IlDasmCustomAttributeMode customAttributeMode)
    {
        const string ildasmExecutable = "ildasm";

        await using var execution = commandExecutor.Begin();

        var inputFilePath = await execution.AddFileAsync(
            fileName: "input.dll",
            arg: peStream,
            bytes: static s => s.TryGetBuffer(out var buffer) ? buffer : s.ToArray(),
            stream: static s => { s.Position = 0; return s; });

        List<string> arguments = ["-utf8"];
        arguments.AddRange(customAttributeMode switch
        {
            IlDasmCustomAttributeMode.Binary => [],
            IlDasmCustomAttributeMode.Verbal => ["-caverbal"],
            IlDasmCustomAttributeMode.Hidden => ["-noca"],
            _ => throw new ArgumentOutOfRangeException(
                nameof(customAttributeMode),
                customAttributeMode,
                "Unrecognized ILDasm custom attribute mode."),
        });
        arguments.Add(inputFilePath);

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
