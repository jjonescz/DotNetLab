using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace DotNetLab;

[SupportedOSPlatform("browser")]
internal sealed partial class WebAssemblyInterop
{
    private const string ModuleName = nameof(WebAssemblyInterop);

    public static Task InitializeAsync => field ??= JSHost.ImportAsync(
        ModuleName,
        "/js/bundle/jslib.js");

    [JSImport("addFile", ModuleName)]
    public static partial Task<string> AddFileAsync(
        string file,
        [JSMarshalAs<JSType.MemoryView>] ArraySegment<byte> bytes);

    [JSImport("removeAddedFiles", ModuleName)]
    public static partial Task RemoveAddedFilesAsync();

    [JSImport("deleteFile", ModuleName)]
    public static partial Task DeleteFileAsync(string file);

    [JSImport("readFile", ModuleName)]
    public static partial Task<string> ReadFileAsTextAsync(string file);

    [JSImport("runCommand", ModuleName)]
    public static partial Task<JSObject> RunCommandAsync(
        string file,
        string[]? arguments,
        string[] files,
        int[] exactUncompressedByteLengths);
}
