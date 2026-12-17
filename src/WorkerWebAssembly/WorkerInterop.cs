using System.Runtime.InteropServices.JavaScript;

namespace DotNetLab;

internal sealed partial class WorkerInterop
{
    private const string ModuleName = "worker-interop.js";
    private const string WasmModuleName = "worker-wasm.js";

    [JSImport("getDotNetConfig", ModuleName)]
    public static partial string GetDotNetConfig();

    [JSImport("addFile", WasmModuleName)]
    public static partial Task<string> AddFileAsync(string file, [JSMarshalAs<JSType.MemoryView>] ArraySegment<byte> bytes);

    [JSImport("removeAddedFiles", WasmModuleName)]
    public static partial Task RemoveAddedFilesAsync();

    [JSImport("runCommand", WasmModuleName)]
    public static partial Task<JSObject> RunCommandAsync(string file, string[]? arguments);
}
