using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using System.Reflection.Metadata;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace DotNetLab;

public static class Executor
{
    public static async Task<string> ExecuteAsync(
        MemoryStream emitStream,
        ImmutableArray<RefAssembly> assemblies,
        Func<object?, string>? formatScriptReturnValue = null)
    {
        var alc = new ExecutorLoader(assemblies);
        try
        {
            var assembly = alc.LoadFromStream(emitStream);

            var entryPoint = assembly.EntryPoint
                ?? throw new ArgumentException("No entry point found in the assembly.");

            int exitCode = 0;
            (string stdout, string stderr) = await Util.CaptureConsoleOutputAsync(
                async () =>
                {
                    // Clear the SynchronizationContext so user code that blocks
                    // on async (e.g., `.GetAwaiter().GetResult()`) does not deadlock.
                    // Without this, continuations from e.g. `Task.Yield()` would try
                    // to marshal back to Blazor's single-threaded renderer context.
                    var previousContext = SynchronizationContext.Current;
                    SynchronizationContext.SetSynchronizationContext(null);
                    try
                    {
                        var result = await InvokeEntryPointCoreAsync(entryPoint);
                        exitCode = result.ExitCode;

                        if (result is { IsScriptReturnValue: true } && formatScriptReturnValue != null)
                        {
                            Console.WriteLine(formatScriptReturnValue(result.ReturnValue));
                        }
                    }
                    catch (Exception e)
                    {
                        Console.Error.WriteLine($"Unhandled exception. {e}");
                        exitCode = unchecked((int)0xE0434352);
                    }
                    finally
                    {
                        SynchronizationContext.SetSynchronizationContext(previousContext);
                    }
                });

            return $"Exit code: {exitCode}\nStdout:\n{stdout}\nStderr:\n{stderr}";
        }
        catch (Exception ex)
        {
            return ex.ToString();
        }
        finally
        {
            alc.Unload();
        }
    }

    public static async Task<int> InvokeEntryPointAsync(MethodInfo entryPoint)
    {
        return (await InvokeEntryPointCoreAsync(entryPoint)).ExitCode;
    }

    private static async Task<EntryPointResult> InvokeEntryPointCoreAsync(MethodInfo entryPoint)
    {
        (object? target, entryPoint, bool isScript) = getEntryPoint(entryPoint);
        var parameters = entryPoint.GetParameters().Length == 0
            ? null
            : new object[] { Array.Empty<string>() };

        object? @return;
        try
        {
            @return = entryPoint.Invoke(target, parameters);
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Throw(ex.InnerException);
            throw ex.InnerException;
        }

        var hasReturnValue = entryPoint.ReturnType != typeof(void);
        switch (@return)
        {
            case Task<int> taskInt:
                @return = await taskInt;
                break;
            case Task<object> taskObject:
                @return = await taskObject;
                break;
            case Task task:
                await task;
                @return = 0;
                hasReturnValue = false;
                break;
            case ValueTask<int> valueTaskInt:
                @return = await valueTaskInt;
                break;
            case ValueTask valueTask:
                await valueTask;
                @return = 0;
                hasReturnValue = false;
                break;
        }

        return new(
            ExitCode: !isScript && @return is int e ? e : 0,
            ReturnValue: @return,
            IsScriptReturnValue: isScript && hasReturnValue);

        // Obtains the async Main method if available because we cannot run the synchronous Main method
        // (because it uses Task.Wait which is unsupported in browser wasm).
        static (object? Target, MethodInfo Method, bool IsScript) getEntryPoint(MethodInfo main)
        {
            try
            {
                var bytes = main.GetMethodBody()?.GetILAsByteArray();
                (object? Target, MethodBase? Method, bool IsScript) invoke = bytes switch
                {
                    // Patterns for async Main method with arguments
                    [
                        (byte)ILOpCode.Ldarg_0,
                        (byte)ILOpCode.Call, _, _, _, _,
                        (byte)ILOpCode.Callvirt, _, _, _, _,
                        (byte)ILOpCode.Stloc_0,
                        (byte)ILOpCode.Ldloca_s, 0,
                        (byte)ILOpCode.Call, _, _, _, _,
                        (byte)ILOpCode.Ret
                    ] => (null, main.Module.ResolveMethod(BitConverter.ToInt32(bytes.AsSpan(2, 4))), false),
                    // Patterns for async Main method without arguments
                    [
                        (byte)ILOpCode.Call, _, _, _, _,
                        (byte)ILOpCode.Callvirt, _, _, _, _,
                        (byte)ILOpCode.Stloc_0,
                        (byte)ILOpCode.Ldloca_s, 0,
                        (byte)ILOpCode.Call, _, _, _, _,
                        (byte)ILOpCode.Ret
                    ] => (null, main.Module.ResolveMethod(BitConverter.ToInt32(bytes.AsSpan(1, 4))), false),
                    // Patterns for AsyncHelpers.HandleAsyncEntryPoint with arguments
                    [
                        (byte)ILOpCode.Ldarg_0,
                        (byte)ILOpCode.Call, _, _, _, _,
                        (byte)ILOpCode.Call, _, _, _, _,
                        (byte)ILOpCode.Ret
                    ] => (null, main.Module.ResolveMethod(BitConverter.ToInt32(bytes.AsSpan(2, 4))), false),
                    // Patterns for AsyncHelpers.HandleAsyncEntryPoint without arguments
                    [
                        (byte)ILOpCode.Call, _, _, _, _,
                        (byte)ILOpCode.Call, _, _, _, _,
                        (byte)ILOpCode.Ret
                    ] => (null, main.Module.ResolveMethod(BitConverter.ToInt32(bytes.AsSpan(1, 4))), false),
                    // Patterns for async Script Main method
                    [
                        (byte)ILOpCode.Newobj, _, _, _, _,
                        (byte)ILOpCode.Callvirt, _, _, _, _,
                        (byte)ILOpCode.Callvirt, _, _, _, _,
                        (byte)ILOpCode.Stloc_0,
                        (byte)ILOpCode.Ldloca_s, 0,
                        (byte)ILOpCode.Call, _, _, _, _,
                        (byte)ILOpCode.Pop,
                        (byte)ILOpCode.Ret
                    ] => CreateScriptMain(main, bytes),
                    _ => (null, null, false),
                };
                static (object? Target, MethodInfo? Method, bool IsScript) CreateScriptMain(MethodInfo main, byte[] bytes)
                {
                    ConstructorInfo? constructor = main.Module.ResolveMethod(BitConverter.ToInt32(bytes.AsSpan(1, 4))) as ConstructorInfo;
                    MethodInfo? initialize = main.Module.ResolveMethod(BitConverter.ToInt32(bytes.AsSpan(6, 4))) as MethodInfo;
                    if (constructor == null || initialize == null) { return (null, null, false); }

                    object instance;

                    try
                    {
                        instance = constructor.Invoke(null);
                    }
                    catch (TargetInvocationException ex) when (ex.InnerException != null)
                    {
                        ExceptionDispatchInfo.Throw(ex.InnerException);
                        throw ex.InnerException;
                    }

                    return (instance, initialize, true);
                }
                if (invoke.Method is MethodInfo { ReturnType: Type type } info && (type == typeof(Task) || type.IsSubclassOf(typeof(Task))))
                {
                    return (invoke.Target, info, invoke.IsScript);
                }
            }
            catch { }
            return (null, main, false);
        }
    }

    private readonly record struct EntryPointResult(int ExitCode, object? ReturnValue, bool IsScriptReturnValue);

    public static async Task<string> RenderComponentToHtmlAsync(
        MemoryStream emitStream,
        string componentTypeName,
        ImmutableArray<RefAssembly> assemblies)
    {
        var alc = new ExecutorLoader(assemblies);
        try
        {
            var assembly = alc.LoadFromStream(emitStream);
            var componentType = assembly.GetType(componentTypeName)
                ?? throw new InvalidOperationException($"Cannot find component '{componentTypeName}' in the assembly.");

            var configureServicesMethod = assembly.GetType("Startup")?
                .GetMethod("ConfigureServices", BindingFlags.Public | BindingFlags.Static, [typeof(IServiceCollection)]);

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IJSRuntime, UnsupportedJavaScriptRuntime>();
            configureServicesMethod?.Invoke(null, [services]);
            var serviceProvider = services.BuildServiceProvider();
            var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
            using var renderer = new HtmlRenderer(serviceProvider, loggerFactory);
            var html = await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var output = await renderer.RenderComponentAsync(componentType);
                return output.ToHtmlString();
            });
            return html;
        }
        finally
        {
            alc.Unload();
        }
    }

    private sealed class UnsupportedJavaScriptRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            return ValueTask.FromException<TValue>(
                new InvalidOperationException($"JavaScript invocation '{identifier}' is not available during static HTML rendering."));
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            return InvokeAsync<TValue>(identifier, args);
        }
    }
}

public sealed class ExecutorLoader(ImmutableArray<RefAssembly> assemblies) : AssemblyLoadContext(nameof(ExecutorLoader), isCollectible: true)
{
    private readonly Dictionary<string, Assembly> loadedAssemblies = new();
    private readonly IReadOnlyDictionary<string, ImmutableArray<byte>> lookup = assemblies
        .Where(a => a.LoadForExecution)
        .ToDictionary(a => a.Name, a => a.Bytes);

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (assemblyName.Name is { } name)
        {
            if (loadedAssemblies.TryGetValue(name, out var loaded))
            {
                return loaded;
            }

            if (lookup.TryGetValue(name, out var bytes))
            {
                var array = ImmutableCollectionsMarshal.AsArray(bytes)!;
                loaded = LoadFromStream(new MemoryStream(array));
                loadedAssemblies.Add(name, loaded);
                return loaded;
            }

            loaded = Default.LoadFromAssemblyName(assemblyName);
            loadedAssemblies.Add(name, loaded);
            return loaded;
        }

        return null;
    }
}
