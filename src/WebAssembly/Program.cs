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
    private readonly WebCommandExecutorOptions commandOptions =
        WebCommandExecutorOptions.FromAssembly(typeof(Program).Assembly);

    public void ConfigureWorkerServices(ServiceCollection services)
    {
        services.AddScoped<IFileSystem, WebFileSystem>();
        services.AddSingleton(commandOptions);
        services.AddScoped<ICommandExecutor, WebCommandExecutor>();
        services.AddTransient<WebCommandExecution>();
    }

    public IEnumerable<string> GetWorkerArguments() => commandOptions.ToWorkerArguments();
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
                Live JIT disassembler is not available on this platform.
                Please choose another JIT tool or use a native app ({App.NativeAppsLink}).

                """;
        }

        outputDisclaimer = OutputDisclaimer.None;
        return result.Text;
    }
}
