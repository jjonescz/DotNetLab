using DotNetLab;
using DotNetLab.Lab;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using System.Runtime.Versioning;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
App.RegisterRootComponents(builder.RootComponents.Add);

builder.Services.AddScoped(sp => new HttpClient
{
    BaseAddress = new Uri(builder.HostEnvironment.BaseAddress),
}.WithDefaultUserAgent());
App.RegisterServices(builder.Services);
builder.Services.AddScoped<IAppHostEnvironment, WebAssemblyAppHostEnvironment>();
builder.Services.AddScoped<IUpdateChecker, WebAssemblyUpdateChecker>();
builder.Services.AddScoped<IScreenInfo, WebAssemblyScreenInfo>();
builder.Services.AddScoped<IWorkerConfigurer, WebAssemblyWorkerConfigurer>();
builder.Services.AddScoped<ICompilerOutputPlugin, WebAssemblyCompilerOutputPlugin>();
builder.Services.AddScoped<IFilePicker, WebFilePicker>();
builder.Services.AddSingleton<IScopedServiceProviderAccessor, SimpleScopedServiceProviderAccessor>();

var host = builder.Build();

App.Initialize(host.Services);

await host.RunAsync();

[SupportedOSPlatform("browser")]
partial class Program;

file sealed class WebAssemblyAppHostEnvironment(IWebAssemblyHostEnvironment webAssemblyHostEnvironment) : IAppHostEnvironment
{
    public string Environment => webAssemblyHostEnvironment.Environment;
    public string BaseAddress => webAssemblyHostEnvironment.BaseAddress;

    public string? LabUrlPrefix => null;

    public DesktopAppLink DesktopAppLink { get; } = new()
    {
        Url = App.NativeAppsLink,
        Title = "Native apps available",
        Description = "Faster version of .NET Lab running on full .NET.",
    };

    public bool SupportsWebWorkers => true;
    public bool SupportsThreads => false;

    public ValueTask<bool> HasHardwareKeyboardAsync() => new(true);
}

[SupportedOSPlatform("browser")]
file sealed class WebAssemblyWorkerConfigurer : IWorkerConfigurer
{
    public void ConfigureWorkerServices(ServiceCollection services)
    {
        services.AddScoped<IFileSystem, WebFileSystem>();
        services.AddScoped<ICommandExecutor, WebCommandExecutor>();
    }
}

file sealed class WebAssemblyCompilerOutputPlugin : ICompilerOutputPlugin
{
    public string GetText(
        OutputInfo? outputInfo,
        CompiledFileLazyResult result,
        out OutputDisclaimer outputDisclaimer,
        ref string? language)
    {
        if (result.Metadata?.MessageKind == MessageKind.JitAsmUnavailable)
        {
            if (outputInfo?.CachedOutput is { Text: { } cachedText, Language: var cachedLanguage } &&
                cachedText != result.Text)
            {
                outputDisclaimer = OutputDisclaimer.JitAsmUnavailableUsingCached;
                language = cachedLanguage;
                return cachedText;
            }

            outputDisclaimer = OutputDisclaimer.None;
            language = null;
            return $"""
                JIT disassembler is not available on this platform.
                Please use a native app instead ({App.NativeAppsLink}).

                """;
        }

        outputDisclaimer = OutputDisclaimer.None;
        return result.Text;
    }
}

file sealed class WebCommandExecutor : ICommandExecutor
{
    public ICommandExecution Begin() => new WebCommandExecution();
}

file sealed class WebCommandExecution : ICommandExecution
{
    public ValueTask DisposeAsync() => default;

    public Task<string> AddFileAsync<T>(string fileName, T arg, Func<T, ArraySegment<byte>> bytes, Func<T, Stream> stream)
    {
        return Task.FromResult(fileName);
    }

    public Task<CommandResult> RunAsync(string fileName, IEnumerable<string>? arguments = null)
    {
        throw new DotNetLabException($"""
            Please enable 'Settings' > 'Advanced' > 'Compile in a background worker thread' to run command '{fileName}' on the web.
            Alternatively, use a native app instead ({App.NativeAppsLink}).

            """);
    }
}
