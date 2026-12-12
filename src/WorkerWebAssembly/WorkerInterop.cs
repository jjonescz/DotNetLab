using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace DotNetLab;

internal sealed partial class WorkerInterop
{
    private const string ModuleName = "worker-interop.js";

    [JSImport("getDotNetConfig", ModuleName)]
    public static partial string GetDotNetConfig();

    [JSImport("run", "worker-wasm.js")]
    public static partial Task<string> RunAsync();
}
