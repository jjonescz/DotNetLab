# .NET Lab

<sup>(aka Razor Lab, formerly also DotNetInternals)</sup>

C# and Razor compiler playground.
<br/>In the browser via Blazor WebAssembly. https://lab.razor.fyi/
<br/>Native app (full .NET, best performance) on [Windows Store](https://apps.microsoft.com/detail/9PCPMM329DZT)
and [Android Play Store](https://play.google.com/store/apps/details?id=me.janjones.dotnetlab).

<table><tr>
<td><a href="https://github.com/jjonescz/DotNetLab"><img src="./src/App/wwwroot/favicon.png" height="40" alt=".NET Lab" /></a></td>
<td><a href="https://apps.microsoft.com/detail/9PCPMM329DZT"><img src="./docs/badges/windows.png" width="150" alt="Windows app" /></a></td>
<td><a href="https://play.google.com/store/apps/details?id=me.janjones.dotnetlab"><img src="./docs/badges/android.png" width="150" alt="Android app" /></a></td>
<td><a href="https://lab.razor.fyi/"><img src="./docs/badges/web.png" width="150" alt="Web app" /></a></td>
</tr></table>

| [C#](https://lab.razor.fyi/#csharp) | [Razor](https://lab.razor.fyi/#razor) |
|:-:|:-:|
| ![C# screenshot](docs/screenshots/csharp.png) | ![Razor screenshot](docs/screenshots/razor.png) |

## Features

- Razor/CSHTML to generated C# code / IR / Syntax Tree / Errors.
- C# to IL / Syntax / IOperation / Symbols / decompiled-C# / JIT Asm / Errors / Execution console output.
- Any Roslyn/Razor compiler version (NuGet official builds or CI builds given PR number / branch / build number).
- Offline support: PWA or Windows desktop native app.
- VSCode Monaco Editor.
- Multiple input sources (especially useful for interlinked Razor components).
- C# Language Services (completions, live diagnostics, code fixes).
- Configuring any C# options (e.g., LangVersion, Features, OptimizationLevel, AllowUnsafe)
  via Roslyn C# APIs or via `#:property` directives (both with editor completions).
- Referencing NuGet packages via `#:package` directives.
- Running diagnostic analyzers (with `#:property RunAnalyzers=true`) and source generators,
  both ones bundled with .NET and custom ones from referenced NuGet packages.

## Development

For prerequisites, see `.github/actions/setup/action.yml`
(in short: you need .NET SDK according to `global.json`
and workloads `wasm-tools wasm-experimental maui-android`).

The recommended startup app for development is `src/Server`.

To hit breakpoints, it is recommended to turn off the worker (in app settings).

- `docs`:
  - [Release process](docs/release-process.md)
- `eng/BuildTools`: build-time tools.
- `eng/BuildTasks`: custom MSBuild tasks.
- `eng/Wap`: Windows Application Packaging project (for publishing the app to Microsoft Store).
- `src/Android`: an Android frontend.
- `src/App`: the core app (shared between `Android`/`Desktop`/`WebAssembly` hosts).
- `src/Compiler`: self-contained project referencing Roslyn/Razor.
  It's reloaded at runtime with a user-chosen version of Roslyn/Razor.
  It should be small (for best reloading perf). It can reference shared code
  which does not depend on Roslyn/Razor from elsewhere (e.g., `Shared.csproj`).
- `src/CoreClr`: code that can be only used by CoreCLR-based (not Mono-based) endpoints.
- `src/Desktop`: desktop host of the `App`.
- `src/RazorAccess`: `internal` access to Razor DLLs (via fake assembly name).
- `src/RoslynAccess`: `internal` access to Roslyn Compiler DLLs (via fake assembly name).
- `src/RoslynCodeStyleAccess`: `internal` access to Roslyn CodeStyle DLLs (via fake assembly name).
- `src/RoslynWorkspaceAccess`: `internal` access to Roslyn Workspace DLLs (via fake assembly name).
- `src/Server`: a Blazor Server entrypoint for easier development of the App
  (it has better tooling support for hot reload and debugging).
- `src/Shared`: code used by `Compiler` that does not depend on Roslyn/Razor.
- `src/Shared*Documentation`: resource-only assemblies that split embedded framework XML docs
  into files below Cloudflare Pages' per-file upload limit.
- `src/WebAssembly`: web-assembly host of the `App` (this is what's deployed online).
  - Trying out published version locally:
    ```ps1
    dotnet tool restore
    dotnet workload restore
    dotnet publish ./src/WebAssembly/ -o output -noAutoResponse
    dotnet serve -d ./output/wwwroot/ -o -q
    ```
- `src/Worker`: a separate component that can be loaded in a web worker (a separate process in the browser),
  so it does all the CPU-intensive work to avoid lagging the user interface.
- `src/WorkerApi`: shared code between `Worker` and `App`.
  This is in preparation for making the worker independent of the app,
  so the app can be optimized (trimming, NativeAOT) and the worker can be loaded more lazily.
- `src/WorkerWebAssembly`: web-assembly host of the `Worker`.
- `test/UnitTests`

## Attribution

- Logo: [OpenMoji](https://openmoji.org/library/emoji-1FAD9-200D-1F7EA/)
- Style: [Fluent UI](https://www.fluentui-blazor.net/)
- Icons: [Fluent UI Icons](https://github.com/microsoft/fluentui-system-icons)

## Related work

Razor REPLs:
- https://blazorrepl.telerik.com/
- https://netcorerepl.telerik.com/
- https://try.mudblazor.com/snippet
- https://blazorfiddle.com/
- https://try.fluentui-blazor.net/snippet

C# REPLs:
- https://dotnetfiddle.net/
- https://onecompiler.com/csharp
- https://www.programiz.com/csharp-programming/online-compiler/
- https://tio.run/#cs-core
- https://github.com/dotnet/try
- https://www.onlinegdb.com/online_csharp_compiler

C# compiler playgrounds:
- https://sharplab.io/
- https://godbolt.org/
- https://github.com/webmaster442/LowSharp
- https://github.com/wherewhere/SharpScript

XAML REPLs:
- https://playground.platform.uno/
- https://xaml.io/

Web IDEs:
- https://github.com/Mythetech/Apollo
- https://github.com/Luthetus/Luthetus.Ide
- https://github.com/knervous/intellisage
