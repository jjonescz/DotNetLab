using BlazorMonaco;
using BlazorMonaco.Editor;
using BlazorMonaco.Languages;
using System.Collections.Concurrent;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Text.Json;
using Timer = System.Timers.Timer;

namespace DotNetLab.Lab;

internal sealed class WorkerController : IAsyncDisposable
{
    private readonly ILogger<WorkerController> logger;
    private readonly Logging logging;
    private readonly IAppHostEnvironment hostEnvironment;
    private readonly SettingsService settingsService;
    private readonly IWorkerConfigurer? workerConfigurer;
    private readonly Dispatcher dispatcher;
    private readonly Lazy<Task<bool>>? isEnabled;
    private readonly Lazy<IServiceProvider> workerServices;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<WorkerOutputMessage>> pendingRequests = new();
    private readonly SemaphoreSlim workerGuard = new(initialCount: 1, maxCount: 1);
    private Task<WorkerInstance?>? worker;
    private int messageId;

    [SupportedOSPlatform("browser")]
    private readonly Lazy<Task> initializeInteropScript = new(() => JSHost.ImportAsync(nameof(WorkerController), "../_content/DotNetLab.App/js/WorkerController.js"));

    public WorkerController(
        ILogger<WorkerController> logger,
        Logging logging,
        IAppHostEnvironment hostEnvironment,
        SettingsService settingsService,
        IWorkerConfigurer? workerConfigurer)
    {
        this.logger = logger;
        this.logging = logging;
        this.hostEnvironment = hostEnvironment;
        this.settingsService = settingsService;
        this.workerConfigurer = workerConfigurer;
        dispatcher = Dispatcher.CreateDefault();
        isEnabled = !hostEnvironment.SupportsWebWorkers ? null : new(ComputeIsEnabledAsync);
        workerServices = new(CreateWorkerServices);
    }

    public event Action<string>? Failed;

    public PingResult? LastPingResult { get; private set; }

    public async ValueTask DisposeAsync()
    {
        await DisposeWorkerAsync();
        workerGuard.Dispose();
    }

    private ValueTask<bool> GetIsEnabledAsync()
    {
        if (isEnabled is null)
        {
            return new(false);
        }

        return new(isEnabled.Value);
    }

    private async Task<bool> ComputeIsEnabledAsync()
    {
        await settingsService.LoadIfNeededAsync();
        return settingsService.EnableWorker;
    }

    [SupportedOSPlatform("browser")]
    private Task EnsureInteropScriptInitializedAsync() => initializeInteropScript.Value;

    private IServiceProvider CreateWorkerServices()
    {
        return WorkerServices.Create(
           baseUrl: hostEnvironment.BaseAddress,
           logLevel: logging.LogLevel,
           configureServices: workerConfigurer is null ? null : workerConfigurer.ConfigureWorkerServices);
    }

    private async Task<WorkerInstance?> GetWorkerAsync()
    {
        if (worker == null)
        {
            await workerGuard.WaitAsync();
            try
            {
                if (worker == null)
                {
                    await RecreateWorkerNoLockAsync();
                    Debug.Assert(worker != null);
                }
            }
            finally
            {
                workerGuard.Release();
            }
        }

        return await worker;
    }

    private async Task DisposeWorkerAsync()
    {
        await workerGuard.WaitAsync();
        try
        {
            await DisposeWorkerNoLockAsync();
        }
        finally
        {
            workerGuard.Release();
        }
    }

    private async Task DisposeWorkerNoLockAsync()
    {
        if (worker != null)
        {
            try
            {
                var w = await worker;
                if (w != null)
                {
                    Debug.Assert(OperatingSystem.IsBrowser());
                    w.PingTimer.Stop();
                    w.PingTimer.Dispose();
                    WorkerControllerInterop.DisposeWorker(w.Handle);
                    w.Handle.Dispose();
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Disposing worker failed.");
            }

            worker = null;
        }

        DiscardPendingRequests("Worker disposed");
    }

    public async Task RecreateWorkerAsync()
    {
        await workerGuard.WaitAsync();
        try
        {
            await RecreateWorkerNoLockAsync();
        }
        finally
        {
            workerGuard.Release();
        }
    }

    private async Task<Task<WorkerInstance?>> RecreateWorkerNoLockAsync()
    {
        if (!await GetIsEnabledAsync())
        {
            if (OperatingSystem.IsBrowser())
            {
                // One-time initialization.
                await JSHost.ImportAsync("worker-interop.js", "../_content/DotNetLab.WorkerWebAssembly/interop.js");
            }

            worker = Task.FromResult<WorkerInstance?>(null);
            return worker;
        }

        if (!OperatingSystem.IsBrowser())
        {
            throw new InvalidOperationException("Workers are only supported in the browser.");
        }

        if (worker == null)
        {
            // One-time initialization.
            await EnsureInteropScriptInitializedAsync();
        }
        else
        {
            Debug.Assert(initializeInteropScript.IsValueCreated);

            // Dispose previous worker.
            await DisposeWorkerNoLockAsync();
        }

        // Complete all pending requests (should be none or from a previous failure).
        DiscardPendingRequests("Worker re-created");

        worker = CreateWorkerAsync();
        return worker;
    }

    private void DiscardPendingRequests(string message, string? fullString = null)
    {
        var failure = new WorkerOutputMessage.Failure(message, fullString ?? message)
        { Id = WorkerOutputMessage.BroadcastId, InputType = WorkerOutputMessage.BroadcastInputType };
        foreach (var kvp in pendingRequests)
        {
            if (pendingRequests.TryRemove(kvp.Key, out var tcs))
            {
                logger.LogDebug("Discarding pending request {Id}", kvp.Key);
                tcs.TrySetResult(failure);
            }
        }
    }

    [SupportedOSPlatform("browser")]
    private async Task<WorkerInstance?> CreateWorkerAsync()
    {
        Debug.Assert(await GetIsEnabledAsync());

        // Some errors like StackOverflow don't propagate correctly from the worker unless we ping it explicitly.
        var pingTimer = new Timer(TimeSpan.FromSeconds(10));
        pingTimer.Elapsed += void (sender, args) =>
        {
            dispatcher.InvokeAsync(async () =>
            {
                pingTimer.Enabled = false;
                LastPingResult = await PostAndReceiveMessageAsync<WorkerInputMessage.Ping, PingResult>(
                    new() { Id = messageId++ });
                pingTimer.Enabled = true;
            });
        };

        var workerReady = new TaskCompletionSource();

        var workerArguments = new List<string>
        {
            hostEnvironment.BaseAddress,
            logging.LogLevel.ToString(),
        };
        if (workerConfigurer is not null)
        {
            workerArguments.AddRange(workerConfigurer.GetWorkerArguments());
        }

        var worker = WorkerControllerInterop.CreateWorker(
            scriptUrl: getWorkerUrl("../_content/DotNetLab.WorkerWebAssembly/main.js", workerArguments),
            messageHandler: void (string data) =>
            {
                dispatcher.InvokeAsync(async () =>
                {
                    var message = JsonSerializer.Deserialize(data, WorkerJsonContext.Default.WorkerOutputMessage)!;
                    logger.Log(
                        message.InputType == nameof(WorkerInputMessage.Ping) ? LogLevel.Trace : LogLevel.Debug,
                        "<= {Id}: {InputType} → {OutputType} ({Size})",
                        message.Id,
                        message.InputType,
                        message.GetType().Name,
                        data.Length.SeparateThousands());
                    if (message is WorkerOutputMessage.Ready)
                    {
                        workerReady.SetResult();
                    }
                    else if (message.Id < 0)
                    {
                        logger.LogError("Unpaired message {Message}", message);

                        // Discard all requests to avoid callers hanging waiting for the unpaired response which we have no way of assigning to a single request.
                        DiscardPendingRequests("Unpaired message received", $"Unpaired message received: {message}");
                    }
                    else if (pendingRequests.TryRemove(message.Id, out var tcs))
                    {
                        tcs.TrySetResult(message);
                    }
                    else
                    {
                        logger.LogWarning("No pending request for message {Id}", message.Id);
                    }
                });
            },
            errorHandler: void (string error) =>
            {
                logger.LogError("Worker error: {Error}", error);
                pingTimer.Stop();
                workerReady.TrySetException(new InvalidOperationException($"Worker error: {error}"));
                dispatcher.InvokeAsync(() =>
                {
                    // Complete all pending requests with the failure.
                    DiscardPendingRequests("Worker error", error);

                    Failed?.Invoke(error);
                    return Task.CompletedTask;
                });
            });
        await workerReady.Task;

        WorkerControllerInterop.WorkerReady(worker);

        pingTimer.Start();

        return new WorkerInstance
        {
            Handle = worker,
            PingTimer = pingTimer,
        };

        static string getWorkerUrl(string url, IEnumerable<string> args)
        {
            // Append args as &arg=...&arg=...&arg=...
            var sb = new StringBuilder(url);
            int i = 0;
            foreach (var arg in args)
            {
                sb.Append(i++ == 0 ? '?' : '&');
                sb.Append("arg=");
                sb.Append(Uri.EscapeDataString(arg));
            }
            return sb.ToString();
        }
    }

    [SupportedOSPlatform("browser")]
    public async Task CollectAndDownloadGcDumpAsync()
    {
        await EnsureInteropScriptInitializedAsync();

        // Download app's GC dump.
        WorkerControllerInterop.CollectAndDownloadGcDump();

        // Download worker's GC dump.
        if (await GetIsEnabledAsync())
        {
            JSObject? worker = (await GetWorkerAsync())?.Handle;
            if (worker == null)
            {
                return;
            }

            WorkerControllerInterop.PostSideMessage(worker, "collect-gc-dump");
        }
    }

    private void LogOutgoingMessage(IWorkerInputMessage message, string details)
    {
        logger.Log(
            message is WorkerInputMessage.Ping ? LogLevel.Trace : LogLevel.Debug,
            "=> {Id}: {Type} ({Details})",
            message.Id,
            message.GetType().Name,
            details);
    }

    private async Task<WorkerOutputMessage> PostMessageUnsafeAsync(IWorkerInputMessage message)
    {
        var workerInstance = await GetWorkerAsync();

        // If there is no background worker, let the in-process worker handle the message.
        if (workerInstance == null)
        {
            var workerServices = this.workerServices.Value;
            var executor = workerServices.GetRequiredService<WorkerInputMessage.IExecutor>();

            if (hostEnvironment.SupportsThreads)
            {
                LogOutgoingMessage(message, details: "bg");
                return await Task.Run(() => message.HandleAndGetOutputAsync(executor));
            }

            LogOutgoingMessage(message, details: "fg");
            return await message.HandleAndGetOutputAsync(executor);
        }

        // Register pending request before sending to avoid race conditions.
        var tcs = new TaskCompletionSource<WorkerOutputMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pendingRequests.TryAdd(message.Id, tcs))
        {
            throw new InvalidOperationException($"Request with ID {message.Id} already exists.");
        }

        // TODO: Use ProtoBuf.
        var serialized = JsonSerializer.Serialize(message, WorkerJsonContext.Default.WorkerInputMessage);
        LogOutgoingMessage(message, details: serialized.Length.SeparateThousands());

        try
        {
            Debug.Assert(OperatingSystem.IsBrowser());

            if (message is WorkerInputMessage.UseCompilerVersion useCompilerVersion &&
                CompilerVersionSpecifier.Parse(useCompilerVersion.Version)
                    .OfType<CompilerVersionSpecifier.LocalId>().FirstOrDefault() is { } local)
            {
                await WorkerControllerInterop.TransferDirectoryAsync(workerInstance.Handle, local.Id);
            }

            WorkerControllerInterop.PostMessage(workerInstance.Handle, serialized);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Sending worker message {Id} failed.", message.Id);
            pendingRequests.TryRemove(message.Id, out _);
            return new WorkerOutputMessage.Failure(ex)
            { Id = message.Id, InputType = message.GetType().Name };
        }

        return await tcs.Task;
    }

    private async void PostMessage<T>(T message)
        where T : IWorkerInputMessage<NoOutput>
    {
        try
        {
            await PostMessageAsync(message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Message {Type} failed.", message.GetType());
        }
    }

    private async Task PostMessageAsync<T>(T message)
        where T : IWorkerInputMessage<NoOutput>
    {
        var incoming = await PostMessageUnsafeAsync(message);
        switch (incoming)
        {
            case WorkerOutputMessage.Empty:
                break;
            case WorkerOutputMessage.Failure failure:
                throw new WorkerException(failure);
            default:
                throw new InvalidOperationException($"Unexpected non-empty message type: {incoming}");
        }
    }

    private async Task<TIn> PostAndReceiveMessageAsync<TOut, TIn>(
        TOut message,
        Func<string, TIn>? fallback = null,
        CancellationToken cancellationToken = default)
        where TOut : IWorkerInputMessage<TIn>
    {
        if (cancellationToken.CanBeCanceled)
        {
            cancellationToken.Register(() =>
            {
                PostMessage(new WorkerInputMessage.Cancel(MessageIdToCancel: message.Id) { Id = messageId++ });
            });
        }

        var incoming = await PostMessageUnsafeAsync(message);
        return incoming switch
        {
            WorkerOutputMessage.Success success => success.Result switch
            {
                null => default!,
                JsonElement jsonElement => jsonElement.Deserialize<TIn>(WorkerJsonContext.Default.Options)!,
                // Can happen when worker is turned off and we do not use serialization.
                TIn result => result,
                var other => throw new InvalidOperationException($"Expected result of type '{typeof(TIn)}', got '{other.GetType()}': {other}"),
            },
            WorkerOutputMessage.Failure failure => fallback switch
            {
                null => throw new WorkerException(failure),
                _ => fallback(failure.FullString),
            },
            WorkerOutputMessage.Ready
            or WorkerOutputMessage.Empty
            => throw new InvalidOperationException($"Unexpected message type: {incoming}"),
        };
    }

    public Task<CompiledAssembly> CompileAsync(CompilationInput input, bool languageServicesEnabled, long inputLoadId)
    {
        return PostAndReceiveMessageAsync(
            new WorkerInputMessage.Compile(input, languageServicesEnabled) { Id = messageId++, InputLoadId = inputLoadId },
            fallback: CompiledAssembly.Fail);
    }

    public Task<string> FormatCodeAsync(string code, bool isScript)
    {
        return PostAndReceiveMessageAsync<WorkerInputMessage.FormatCode, string>(
            new(code, isScript) { Id = messageId++ });
    }

    public Task<CompiledFileLazyResult> GetOutputAsync(CompilationInput input, string? file, string outputType)
    {
        return PostAndReceiveMessageAsync<WorkerInputMessage.GetOutput, CompiledFileLazyResult>(
            new(input, file, outputType) { Id = messageId++ });
    }

    /// <summary>
    /// Instructs the <see cref="DependencyRegistry"/> to use this package.
    /// </summary>
    public async Task<bool> UseCompilerVersionAsync(CompilerKind compilerKind, string? version, BuildConfiguration configuration, bool forceReload = false)
    {
        var message = new WorkerInputMessage.UseCompilerVersion(
            CompilerKind: compilerKind,
            Version: version,
            Configuration: configuration,
            ForceReload: forceReload)
        {
            Id = messageId++,
        };

        if (!OperatingSystem.IsBrowser())
        {
            return await PostAndReceiveMessageAsync<WorkerInputMessage.UseCompilerVersion, bool>(message);
        }

        await EnsureInteropScriptInitializedAsync();
        var directoryId = CompilerVersionSpecifier.Parse(version)
            .OfType<CompilerVersionSpecifier.LocalId>().FirstOrDefault()?.Id;
        await WorkerControllerInterop.BeginDirectoryUseAsync(compilerKind.ToString(), message.Id, directoryId);
        try
        {
            return await PostAndReceiveMessageAsync<WorkerInputMessage.UseCompilerVersion, bool>(message);
        }
        finally
        {
            await WorkerControllerInterop.EndDirectoryUseAsync(message.Id);
        }
    }

    public Task<PackageDependencyInfo?> GetCompilerDependencyInfoAsync(CompilerKind compilerKind)
    {
        return PostAndReceiveMessageAsync<WorkerInputMessage.GetCompilerDependencyInfo, PackageDependencyInfo?>(
            new(compilerKind) { Id = messageId++ });
    }

    public Task<List<SdkVersionInfo>> GetSdkVersionsAsync()
    {
        return PostAndReceiveMessageAsync<WorkerInputMessage.GetSdkVersions, List<SdkVersionInfo>>(
            new() { Id = messageId++ });
    }

    public Task<SdkInfo> GetSdkInfoAsync(string versionToLoad)
    {
        return PostAndReceiveMessageAsync<WorkerInputMessage.GetSdkInfo, SdkInfo>(
            new(versionToLoad) { Id = messageId++ });
    }

    public Task<string?> TryGetSubRepoCommitHashAsync(string monoRepoCommitHash, string subRepoUrl)
    {
        return PostAndReceiveMessageAsync<WorkerInputMessage.TryGetSubRepoCommitHash, string?>(
            new(monoRepoCommitHash, subRepoUrl) { Id = messageId++ });
    }

    public Task<string> ProvideCompletionItemsAsync(string modelUri, Position position, CompletionContext context, CancellationToken cancellationToken)
    {
        return PostAndReceiveMessageAsync<WorkerInputMessage.ProvideCompletionItems, string>(
            new(modelUri, position, context) { Id = messageId++ },
            cancellationToken: cancellationToken);
    }

    public Task<string?> ResolveCompletionItemAsync(MonacoCompletionItem item, CancellationToken cancellationToken)
    {
        return PostAndReceiveMessageAsync<WorkerInputMessage.ResolveCompletionItem, string?>(
            new(item) { Id = messageId++ },
            cancellationToken: cancellationToken);
    }

    public Task<string?> ProvideSemanticTokensAsync(string modelUri, string? rangeJson, bool debug, CancellationToken cancellationToken)
    {
        return PostAndReceiveMessageAsync<WorkerInputMessage.ProvideSemanticTokens, string?>(
            new(modelUri, rangeJson, debug) { Id = messageId++ },
            cancellationToken: cancellationToken);
    }

    public Task<string?> ProvideCodeActionsAsync(string modelUri, string? rangeJson, CancellationToken cancellationToken)
    {
        return PostAndReceiveMessageAsync<WorkerInputMessage.ProvideCodeActions, string?>(
            new(modelUri, rangeJson) { Id = messageId++ },
            cancellationToken: cancellationToken);
    }

    public Task<string?> ProvideHoverAsync(string modelUri, string positionJson, CancellationToken cancellationToken)
    {
        return PostAndReceiveMessageAsync<WorkerInputMessage.ProvideHover, string?>(
            new(modelUri, positionJson) { Id = messageId++ },
            cancellationToken: cancellationToken);
    }

    public Task<string?> ProvideSignatureHelpAsync(string modelUri, string positionJson, string contextJson, CancellationToken cancellationToken)
    {
        return PostAndReceiveMessageAsync<WorkerInputMessage.ProvideSignatureHelp, string?>(
            new(modelUri, positionJson, contextJson) { Id = messageId++ },
            cancellationToken: cancellationToken);
    }

    public Task OnDidChangeWorkspaceAsync(ImmutableArray<ModelInfo> models, bool refresh, long inputLoadId)
    {
        return PostMessageAsync(
            new WorkerInputMessage.OnDidChangeWorkspace(models, refresh) { Id = messageId++, InputLoadId = inputLoadId });
    }

    public async Task OnDidChangeModelContentAsync(string modelUri, ModelContentChangedEvent args)
    {
        await PostMessageAsync(
            new WorkerInputMessage.OnDidChangeModelContent(modelUri, args) { Id = messageId++ });
    }

    public Task OnInputLoadedAsync(CompilerConfiguration config, CompilationInput input, CompiledAssembly? cachedOutput, long inputLoadId)
    {
        return PostMessageAsync(
            new WorkerInputMessage.OnInputLoaded(config, input, cachedOutput) { Id = messageId++, InputLoadId = inputLoadId });
    }

    public Task<ImmutableArray<MarkerData>> GetDiagnosticsAsync(string modelUri)
    {
        return PostAndReceiveMessageAsync<WorkerInputMessage.GetDiagnostics, ImmutableArray<MarkerData>>(
            new(modelUri) { Id = messageId++ });
    }
}

internal sealed class WorkerInstance
{
    public required JSObject Handle { get; init; }
    public required Timer PingTimer { get; init; }
}

internal static partial class WorkerControllerInterop
{
    [JSImport("createWorker", nameof(WorkerController))]
    public static partial JSObject CreateWorker(
        string scriptUrl,
        [JSMarshalAs<JSType.Function<JSType.String>>]
        Action<string> messageHandler,
        [JSMarshalAs<JSType.Function<JSType.String>>]
        Action<string> errorHandler);

    [JSImport("workerReady", nameof(WorkerController))]
    public static partial void WorkerReady(JSObject workerSetup);

    [JSImport("postMessage", nameof(WorkerController))]
    public static partial void PostMessage(JSObject workerSetup, string message);

    [JSImport("postSideMessage", nameof(WorkerController))]
    public static partial void PostSideMessage(JSObject workerSetup, string type);

    [JSImport("transferDirectory", nameof(WorkerController))]
    public static partial Task TransferDirectoryAsync(JSObject workerSetup, string directoryId);

    [JSImport("beginDirectoryUse", nameof(WorkerController))]
    public static partial Task BeginDirectoryUseAsync(string compilerKind, int requestId, string? directoryId);

    [JSImport("endDirectoryUse", nameof(WorkerController))]
    public static partial Task EndDirectoryUseAsync(int requestId);

    [JSImport("disposeWorker", nameof(WorkerController))]
    public static partial void DisposeWorker(JSObject workerSetup);

    [JSImport("collectAndDownloadGcDump", nameof(WorkerController))]
    public static partial void CollectAndDownloadGcDump();
}

internal sealed class WorkerException : DotNetLabException
{
    public WorkerException(string shortMessage, string fullMessage)
        : base(fullMessage)
    {
        ShortMessage = shortMessage;
    }

    public WorkerException(WorkerOutputMessage.Failure failure)
        : this(shortMessage: failure.Message, fullMessage: failure.FullString) { }

    public WorkerException(string message) : this(message, message) { }

    public string ShortMessage { get; }
}

public interface IWorkerConfigurer
{
    void ConfigureWorkerServices(ServiceCollection services);

    IEnumerable<string> GetWorkerArguments() => [];
}
