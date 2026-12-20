using BlazorMonaco.Editor;
using BlazorMonaco.Languages;
using Microsoft.JSInterop;
using System.IO.Compression;

namespace DotNetLab.Lab;

internal sealed class LanguageServicesClient(
    ILoggerFactory loggerFactory,
    ILogger<LanguageServicesClient> logger,
    IJSRuntime jsRuntime,
    WorkerController worker,
    BlazorMonacoInterop blazorMonacoInterop)
    : IAsyncDisposable
{
    private readonly LanguageSelector cSharpLanguageSelector = new(CompiledAssembly.CSharpLanguageId);
    private readonly LanguageSelector outputLanguageSelector = new(CompiledAssembly.OutputLanguageId);
    private IAsyncDisposable? completionProvider, semanticTokensProvider, codeActionProvider, hoverProvider, signatureHelpProvider;
    private IAsyncDisposable? outputSemanticTokensProvider, outputDefinitionProvider;
    private int outputRegistered;
    private DebounceInfo completionDebounce = new(new CancellationTokenSource());
    private DebounceInfo diagnosticsDebounce = new(new CancellationTokenSource());
    private (string ModelUri, string? RangeJson, Task<string?> Result)? lastCodeActions;
    private (CompiledFileOutputMetadata Metadata, DocumentMapping OutputToOutput)? outputCache;
    // Opening input can precede provider registration; replay it after workspace installation.
    private LoadedInput? pendingLoadedInput;

    private sealed record LoadedInput(CompilerConfiguration Config, CompilationInput Input, long InputLoadId);

    public bool Enabled => completionProvider != null;

    public (string ModelUri, CompiledFileOutputMetadata? Metadata)? CurrentMetadata { get; set; }

    public async ValueTask DisposeAsync()
    {
        await UnregisterAsync();
        await outputSemanticTokensProvider?.DisposeAsync();
        await outputDefinitionProvider?.DisposeAsync();
        completionDebounce.Dispose();
        diagnosticsDebounce.Dispose();
    }

    public bool TryGetOutputToOutputMapping(CompiledFileOutputMetadata metadata, out DocumentMapping result)
    {
        if (metadata.OutputToOutput == null)
        {
            result = default;
            return false;
        }

        if (outputCache is not { Metadata: var m, OutputToOutput: var mapping } ||
            metadata != m)
        {
            mapping = DocumentMapping.Deserialize(metadata.OutputToOutput);
            outputCache = (metadata, mapping);
        }

        result = mapping;
        return true;
    }

    private static Task<TOut> DebounceAsync<TIn, TOut>(ref DebounceInfo info, TIn args, TOut fallback, Func<TIn, CancellationToken, Task<TOut>> handler, bool skipDebounce = false, CancellationToken cancellationToken = default)
    {
        TimeSpan wait = TimeSpan.FromSeconds(1) - (DateTime.UtcNow - info.Timestamp);
        info.CancellationTokenSource.Cancel();
        info.CancellationTokenSource.Dispose();
#pragma warning disable CA2000 // Dispose objects before losing scope - ownership transferred to DebounceInfo
        info = new(CancellationTokenSource.CreateLinkedTokenSource(cancellationToken));
#pragma warning restore CA2000

        if (skipDebounce)
        {
            return handler(args, cancellationToken);
        }

        return debounceAsync(wait, info.CancellationTokenSource.Token, args, fallback, handler, cancellationToken);

        static async Task<TOut> debounceAsync(TimeSpan wait, CancellationToken debounceToken, TIn args, TOut fallback, Func<TIn, CancellationToken, Task<TOut>> handler, CancellationToken userToken)
        {
            try
            {
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, debounceToken);
                }

                debounceToken.ThrowIfCancellationRequested();

                return await handler(args, userToken);
            }
            catch (OperationCanceledException)
            {
                return fallback;
            }
        }
    }

    public async Task EnableAsync(bool enable)
    {
        // Output language services are "static" (provided directly from our compiler
        // and don't need to react to live changes) and hence are always enabled.
        await RegisterOutputAsync();

        if (enable)
        {
            await RegisterAsync();
        }
        else
        {
            await UnregisterAsync();
        }
    }

    private async Task RegisterOutputAsync()
    {
        if (Interlocked.CompareExchange(ref outputRegistered, 1, 0) != 0)
        {
            return;
        }

        outputSemanticTokensProvider = await blazorMonacoInterop.RegisterSemanticTokensProviderAsync(outputLanguageSelector, new(loggerFactory)
        {
            Legend = new SemanticTokensLegend
            {
                TokenTypes = SemanticTokensUtil.TokenTypes.LspValues,
                TokenModifiers = SemanticTokensUtil.TokenModifiers.LspValues,
            },
            ProvideSemanticTokens = (modelUri, rangeJson, debug, cancellationToken) =>
            {
                if (CurrentMetadata is { } m &&
                    m.ModelUri == modelUri &&
                    m.Metadata?.SemanticTokens is { } semanticTokens)
                {
                    var decompressed = GZipStream.Decompress(Convert.FromBase64String(semanticTokens));
                    return Task.FromResult<string?>(Convert.ToBase64String(decompressed));
                }

                return Task.FromResult<string?>(string.Empty);
            },
            RegisterRangeProvider = false,
        });

        outputDefinitionProvider = await blazorMonacoInterop.RegisterDefinitionProviderAsync(outputLanguageSelector, new(loggerFactory)
        {
            ProvideDefinition = (modelUri, offset) =>
            {
                if (CurrentMetadata is { } m &&
                    m.ModelUri == modelUri &&
                    m.Metadata != null &&
                    TryGetOutputToOutputMapping(m.Metadata, out var mapping) &&
                    mapping.TryFind(offset, out var sourceSpan, out var targetSpan))
                {
                    return targetSpan;
                }

                return null;
            },
        });
    }

    private async Task RegisterAsync()
    {
        if (completionProvider != null)
        {
            return;
        }

        completionProvider = await blazorMonacoInterop.RegisterCompletionProviderAsync(cSharpLanguageSelector, new(loggerFactory)
        {
            TriggerCharacters = [" ", "(", "=", "#", ".", "<", "[", "{", "\"", "/", ":", ">", "~"],
            ProvideCompletionItemsFunc = (modelUri, position, context, cancellationToken) =>
            {
                return DebounceAsync(
                    ref completionDebounce,
                    (worker, modelUri, position, context),
                    """{"suggestions":[],"isIncomplete":true}""",
                    static (args, cancellationToken) => args.worker.ProvideCompletionItemsAsync(args.modelUri, args.position, args.context, cancellationToken),
                    cancellationToken: cancellationToken);
            },
            ResolveCompletionItemFunc = worker.ResolveCompletionItemAsync,
        });

        codeActionProvider = await blazorMonacoInterop.RegisterCodeActionProviderAsync(cSharpLanguageSelector, new(loggerFactory)
        {
            ProvideCodeActions = (modelUri, rangeJson, cancellationToken) =>
            {
                if (lastCodeActions is { } cached &&
                    cached.ModelUri == modelUri && cached.RangeJson == rangeJson)
                {
                    return cached.Result;
                }

                var result = worker.ProvideCodeActionsAsync(modelUri, rangeJson, cancellationToken);
                lastCodeActions = (modelUri, rangeJson, result);
                return result;
            },
        });

        hoverProvider = await blazorMonacoInterop.RegisterHoverProviderAsync(cSharpLanguageSelector, new(loggerFactory)
        {
            ProvideHover = worker.ProvideHoverAsync,
        });

        signatureHelpProvider = await blazorMonacoInterop.RegisterSignatureHelpProviderAsync(cSharpLanguageSelector, new(loggerFactory)
        {
            ProvideSignatureHelp = worker.ProvideSignatureHelpAsync,
        });
    }

    private async Task RegisterSemanticTokensProviderAsync()
    {
        semanticTokensProvider = await blazorMonacoInterop.RegisterSemanticTokensProviderAsync(cSharpLanguageSelector, new(loggerFactory)
        {
            Legend = new SemanticTokensLegend
            {
                TokenTypes = SemanticTokensUtil.TokenTypes.LspValues,
                TokenModifiers = SemanticTokensUtil.TokenModifiers.LspValues,
            },
            ProvideSemanticTokens = worker.ProvideSemanticTokensAsync,
        });
    }

    private async Task UnregisterAsync()
    {
        InvalidateCaches();
        await Task.WhenAll(
            UnregisterOneAsync(ref completionProvider),
            UnregisterOneAsync(ref semanticTokensProvider),
            UnregisterOneAsync(ref codeActionProvider),
            UnregisterOneAsync(ref hoverProvider),
            UnregisterOneAsync(ref signatureHelpProvider));
    }

    private static Task UnregisterOneAsync(ref IAsyncDisposable? disposable)
    {
        if (disposable is not null)
        {
            var result = disposable.DisposeAsync();
            disposable = null;
            return result.AsTask();
        }

        return Task.CompletedTask;
    }

    private void InvalidateCaches()
    {
        lastCodeActions = null;
    }

    public async Task OnDidChangeWorkspaceAsync(ImmutableArray<ModelInfo> models, string? activeModelUri, long inputLoadId, bool refresh = false)
    {
        if (!Enabled)
        {
            return;
        }

        var loadedInput = pendingLoadedInput;
        InvalidateCaches();

        try
        {
            await worker.OnDidChangeWorkspaceAsync(models, refresh, inputLoadId);
        }
        catch (Exception ex)
        {
            // Avoid crashing the whole front-end when language services are crashing (can happen if mismatched compiler version is loaded
            // in which case we still want to allow users to use the compiler even though language services are busted).
            logger.LogError(ex, "Updating language services workspace failed");
        }

        if (loadedInput is not null && ReferenceEquals(loadedInput, pendingLoadedInput) &&
            loadedInput.InputLoadId == inputLoadId)
        {
            // Keep the loaded settings, but don't restore diagnostics that may predate disabled-time edits.
            await OnInputLoadedAsync(loadedInput.Config, loadedInput.Input, cachedOutput: null, activeModelUri, loadedInput.InputLoadId);
        }
        else if (pendingLoadedInput is null)
        {
            _ = UpdateDiagnosticsAsync(activeModelUri);
        }

        if (refresh)
        {
            // Refresh semantic tokens which might be outdated after compilation (e.g., due to new references).
            await UnregisterOneAsync(ref semanticTokensProvider);
            await RegisterSemanticTokensProviderAsync();
        }
    }

    public void OnDidChangeModel(ModelChangedEvent args)
    {
        if (!Enabled)
        {
            return;
        }

        _ = UpdateDiagnosticsAsync(args.NewModelUrl);
    }

    public async Task OnDidChangeModelContentAsync(string modelUri, ModelContentChangedEvent args, string? activeModelUri)
    {
        if (!Enabled)
        {
            return;
        }

        InvalidateCaches();

        try
        {
            await worker.OnDidChangeModelContentAsync(modelUri, args);
        }
        catch (Exception ex)
        {
            // Avoid crashing the whole front-end when language services are crashing (can happen if mismatched compiler version is loaded
            // in which case we still want to allow users to use the compiler even though language services are busted).
            logger.LogError(ex, "Updating language services model failed");
        }

        _ = UpdateDiagnosticsAsync(activeModelUri);
    }

    public async Task<bool> OnInputLoadedAsync(CompilerConfiguration config, CompilationInput input, CompiledAssembly? cachedOutput, string? activeModelUri, long inputLoadId)
    {
        if (!Enabled)
        {
            pendingLoadedInput = new(config, input, inputLoadId);
            return false;
        }

        pendingLoadedInput = null;
        try
        {
            await worker.OnInputLoadedAsync(config, input, cachedOutput, inputLoadId);
        }
        catch (Exception ex)
        {
            // Avoid crashing the whole front-end when language services are crashing (can happen if mismatched compiler version is loaded
            // in which case we still want to allow users to use the compiler even though language services are busted).
            logger.LogError(ex, "Informing language services about loaded input failed");

            return false;
        }

        return await UpdateDiagnosticsAfterCompilationAsync(activeModelUri);
    }

    public Task<bool> UpdateDiagnosticsAfterCompilationAsync(string? activeModelUri)
    {
        return UpdateDiagnosticsAsync(activeModelUri, afterCompilation: true);
    }

    private async Task<bool> UpdateDiagnosticsAsync(string? modelUri, bool afterCompilation = false)
    {
        if (modelUri == null)
        {
            return false;
        }

        try
        {
            await DebounceAsync(ref diagnosticsDebounce, (worker, jsRuntime, modelUri), 0, static async (args, cancellationToken) =>
            {
                var (worker, jsRuntime, modelUri) = args;
                var markers = (await worker.GetDiagnosticsAsync(modelUri))
                    .Select(static m => m.WithSeverityIcon())
                    .ToList();
                var model = await BlazorMonaco.Editor.Global.GetModel(jsRuntime, modelUri);
                cancellationToken.ThrowIfCancellationRequested();
                await BlazorMonaco.Editor.Global.SetModelMarkers(jsRuntime, model, MonacoConstants.MarkersOwner, markers);
                return 0;
            },
            // Skip debounce to ensure compiler diagnostics are merged with IDE diagnostics.
            skipDebounce: afterCompilation);

            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Updating diagnostics failed");

            return false;
        }
    }
}

internal readonly struct DebounceInfo(CancellationTokenSource cts) : IDisposable
{
    public CancellationTokenSource CancellationTokenSource { get; } = cts;
    public DateTime Timestamp { get; } = DateTime.UtcNow;

    public void Dispose()
    {
        CancellationTokenSource.Dispose();
    }
}
