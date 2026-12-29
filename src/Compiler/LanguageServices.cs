using BlazorMonaco;
using BlazorMonaco.Editor;
using BlazorMonaco.Languages;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Classification;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.Completion;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.QuickInfo;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;

namespace DotNetLab;

internal sealed class LanguageServices : ILanguageServices
{
    private readonly ILogger<LanguageServices> logger;
    private readonly Compiler compiler;
    private readonly ICompilerAssemblyLoader compilerAssemblyLoader;
    private readonly AsyncLock workspaceLock = new();
    private readonly AdhocWorkspace workspace;
    private readonly ProjectId projectId;
    private readonly IDisposable? roslynLoggerRegistration;

    /// <summary>
    /// Project containing the <see cref="CompilationInput.Configuration"/>.
    /// </summary>
    private readonly ProjectId configurationProjectId;

    private readonly ConditionalWeakTable<DocumentId, string> modelUris = new();
    private readonly ImmutableArray<AnalyzerReference> builtInAnalyzerReferences;
    private readonly FrozenSet<string> ideOnlyDiagnosticIds;
    private (DocumentId DocId, RoslynCompletionList List)? lastCompletions;
    private CompiledAssembly? compilerDiagnostics;
    private LiveCompilationResult? compilationResult;
    private ImmutableArray<MetadataReference> additionalConfigurationReferences;
    private ImmutableArray<DocumentId> additionalSourceDocuments;

    /// <summary>
    /// When true, skips live IDE diagnostic computation because the current input's compilation state is not available;
    /// cached compilation diagnostics can still be displayed.
    /// </summary>
    /// <remarks>
    /// Compilation options (the special <c>Configuration.cs</c> file, and file-level directives) are applied only on explicit compilation.
    /// While editing, it is acceptable that language services use the last applied options until recompilation.
    /// However, after input load/navigation, that would be confusing, so we use this flag to defer diagnostics if the loaded input needs unavailable state,
    /// rather than report diagnostics using defaults or a previous input's state.
    /// This is not a general "options changed" flag: it is preserved through edits and recomputed on load/compilation.
    /// Only recompilation can restore packages or execute configuration code,
    /// but in the future language services could react to simple directive changes.
    /// </remarks>
    private bool notFullyInitialized;

    private bool runAnalyzers;
    private bool includeHiddenDiagnostics;
    private OutputKind defaultOutputKind = Compiler.GetDefaultOutputKind([]);

    public LanguageServices(
        ILogger<LanguageServices> logger,
        Compiler compiler,
        ICompilerAssemblyLoader compilerAssemblyLoader)
    {
        this.logger = logger;
        this.compiler = compiler;
        this.compilerAssemblyLoader = compilerAssemblyLoader;

        if (logger.IsEnabled(LogLevel.Trace))
        {
            roslynLoggerRegistration = RoslynWorkspaceAccessors.RegisterLogger(message => logger.LogTrace("Roslyn: {Message}", message));
        }

        workspace = new(MefHostServices.Create(
            [
                .. MefHostServices.DefaultAssemblies,
                typeof(FileLevelDirectiveCompletionProvider).Assembly,
                typeof(RoslynWorkspaceAccessors).Assembly,
            ]));

        var roslynCodeStyleAnalyzers = findRoslynCodeStyleAnalyzers();
        ideOnlyDiagnosticIds = roslynCodeStyleAnalyzers
            .SelectMany(static a => a.SupportedDiagnostics)
            .Select(static d => d.Id)
            .ToFrozenSet();

        builtInAnalyzerReferences =
        [
            // CompilerDiagnosticAnalyzer for CodeFixService (which only works on analyzer diagnostics).
            new AnalyzerImageReference([RoslynAccessors.GetCSharpCompilerDiagnosticAnalyzer()]).RegisterAnalyzer(),
            new AnalyzerImageReference(roslynCodeStyleAnalyzers).RegisterAnalyzer(),
        ];

        projectId = createProject(configuration: false);
        configurationProjectId = createProject(configuration: true);

        ProjectId createProject(bool configuration)
        {
            string name = configuration ? "ConfigurationProject" : "TestProject";
            var compilationOptions = configuration
                ? Compiler.CreateConfigurationCompilationOptions()
                : Compiler.CreateDefaultCompilationOptions(defaultOutputKind);
            var project = workspace
                .AddProject(name, LanguageNames.CSharp)
                .AddMetadataReferences(RefAssemblyMetadata.All)
                .WithAnalyzerReferences(builtInAnalyzerReferences)
                .WithParseOptions(Compiler.CreateDefaultParseOptions())
                .WithCompilationOptions(compilationOptions);

            if (configuration)
            {
                project = project.AddDocument("GlobalUsings.cs", Compiler.ConfigurationGlobalUsings).Project;
            }

            ApplyChanges(project.Solution);
            return project.Id;
        }

        static ImmutableArray<DiagnosticAnalyzer> findRoslynCodeStyleAnalyzers()
        {
            return RoslynCodeStyleAccessors.GetRoslynCodeStyleAssembly().GetTypes()
                .Where(static t =>
                    t.GetCustomAttributesData().Any(static a => a.AttributeType.FullName == "Microsoft.CodeAnalysis.Diagnostics.DiagnosticAnalyzerAttribute") &&
                    t.IsSubclassOf(typeof(DiagnosticAnalyzer)))
                .Select(static t => (DiagnosticAnalyzer)Activator.CreateInstance(t)!)
                .ToImmutableArray();
        }
    }

    public void Dispose()
    {
        workspace.Dispose();
        workspaceLock.Dispose();
        roslynLoggerRegistration?.Dispose();
    }

    /// <returns>
    /// JSON-serialized <see cref="MonacoCompletionList"/>.
    /// We serialize here to avoid serializing twice unnecessarily
    /// (first on Worker to App interface, then on App to Monaco interface).
    /// </returns>
    public async Task<string> ProvideCompletionItemsAsync(string modelUri, Position position, MonacoCompletionContext context, CancellationToken cancellationToken)
    {
        if (!TryGetDocument(modelUri, out var document))
        {
            return """{"suggestions":[]}""";
        }

        var sw = Stopwatch.StartNew();
        try
        {
            var text = await document.GetTextAsync(cancellationToken);
            int caretPosition = text.Lines.GetPosition(position.ToLinePosition());
            var service = CompletionService.GetService(document)!;

            var completionTrigger = context switch
            {
                { TriggerKind: MonacoCompletionTriggerKind.TriggerCharacter, TriggerCharacter: [.., var c] } => RoslynCompletionTrigger.CreateInsertionTrigger(c),
                _ => RoslynCompletionTrigger.Invoke,
            };

            bool shouldTriggerCompletion = service.ShouldTriggerCompletion(text, caretPosition, completionTrigger);
            if (completionTrigger.Kind is RoslynCompletionTriggerKind.Insertion
                && !shouldTriggerCompletion)
            {
                logger.LogDebug("Determined completions should not trigger in {Milliseconds} ms", sw.ElapsedMilliseconds.SeparateThousands());
                return """{"suggestions":[]}""";
            }

            var completions = await service.GetCompletionsAsync(document, caretPosition, trigger: completionTrigger, cancellationToken: cancellationToken);
            lastCompletions = (document.Id, completions);
            var time1 = sw.ElapsedMilliseconds;
            sw.Restart();
            var result = completions.ToCompletionList();
            var time2 = sw.ElapsedMilliseconds;
            logger.LogDebug("Got completions ({Count}) for {Position} in {Milliseconds1} + {Milliseconds2} ms", completions.ItemsList.Count, position.Stringify(), time1.SeparateThousands(), time2.SeparateThousands());
            return JsonSerializer.Serialize(result, BlazorMonacoJsonContext.Default.MonacoCompletionList);
        }
        catch (OperationCanceledException)
        {
            logger.LogDebug("Canceled completions for {Position} in {Time} ms", position.Stringify(), sw.ElapsedMilliseconds.SeparateThousands());
            return """{"suggestions":[],"isIncomplete":true}""";
        }
    }

    /// <returns>
    /// JSON-serialized <see cref="MonacoCompletionItem"/>.
    /// We serialize here to avoid serializing twice unnecessarily
    /// (first on Worker to App interface, then on App to Monaco interface).
    /// </returns>
    /// <remarks>
    /// For inspiration, see <see href="https://github.com/dotnet/roslyn/blob/7c625024a1984d9f04f317940d518402f5898758/src/LanguageServer/Protocol/Handler/Completion/CompletionResultFactory.cs#L565"/>.
    /// </remarks>
    public async Task<string?> ResolveCompletionItemAsync(MonacoCompletionItem item, CancellationToken cancellationToken)
    {
        // Try to find the corresponding Roslyn item.
        if (lastCompletions is not (var docId, var lastCompletionList) ||
            lastCompletionList.ItemsList.TryAt(item.Index) is not { } foundItem ||
            GetTextDocument(docId) is not Document document)
        {
            return null;
        }

        try
        {
            // Fill documentation.
            var service = CompletionService.GetService(document)!;
            await PrepareDocumentationAsync(document, cancellationToken);
            var description = await service.GetDescriptionAsync(document, foundItem, cancellationToken);
            item.Documentation = description?.Text;

            // Fill complex edits (e.g., snippet like `prop` or a type which needs `using` added).
            if (foundItem.IsComplexTextEdit)
            {
                item.AdditionalTextEdits = new();
                var completionChange = await service.GetChangeAsync(document, foundItem, cancellationToken: cancellationToken);
                var text = await document.GetTextAsync(cancellationToken);
                foreach (var change in completionChange.TextChanges)
                {
                    // If this edit is for the original span, it should be in InsertText to work correctly.
                    if (change.Span.Start == foundItem.Span.Start)
                    {
                        Debug.Assert(item.InsertText == "");
                        item.InsertText = change.NewText;
                    }
                    else
                    {
                        item.AdditionalTextEdits.Add(new()
                        {
                            Text = change.NewText,
                            Range = change.Span.ToRange(text.Lines),
                        });
                    }
                }
            }

            // Fill inline description.
            if (!string.IsNullOrEmpty(foundItem.InlineDescription))
            {
                item.Detail = foundItem.InlineDescription;
            }

            return JsonSerializer.Serialize(item, BlazorMonacoJsonContext.Default.MonacoCompletionItem);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <returns>
    /// Base64-encoded data (int32 array), see <see href="https://code.visualstudio.com/api/references/vscode-api#SemanticTokens"/>.
    /// </returns>
    /// <remarks>
    /// For inspiration, see <see href="https://github.com/dotnet/vscode-csharp/blob/4a83d86909df71ce209b3945e3f4696132cd3d45/src/omnisharp/features/semanticTokensProvider.ts#L161"/>
    /// and <see href="https://github.com/dotnet/roslyn/blob/7c625024a1984d9f04f317940d518402f5898758/src/LanguageServer/Protocol/Handler/SemanticTokens/SemanticTokensHelpers.cs#L22"/>.
    /// </remarks>
    public Task<string?> ProvideSemanticTokensAsync(string modelUri, string? rangeJson, bool debug, CancellationToken cancellationToken)
    {
        if (!TryGetDocument(modelUri, out var document))
        {
            return SemanticTokensUtil.EmptyResponse;
        }

        return ConvertSemanticTokensAsync(logger, docPath: $"in/{document.FilePath}", rangeJson: rangeJson, debug, async (range) =>
        {
            var text = await document.GetTextAsync(cancellationToken);
            var lines = text.Lines;
            var span = range is null ? text.FullRange : range.ToSpan(lines);
            var classifiedSpansMutable = (await Classifier.GetClassifiedSpansAsync(document, span, cancellationToken)).AsList();
            return (text, classifiedSpansMutable);
        });
    }

    public static async Task<string?> ConvertSemanticTokensAsync(ILogger logger, string? docPath, string? rangeJson, bool debug, Func<MonacoRange?, ValueTask<(SourceText, IList<ClassifiedSpan>)>> factory)
    {
        var sw = Stopwatch.StartNew();
        var range = rangeJson is null ? null : JsonSerializer.Deserialize(rangeJson, BlazorMonacoJsonContext.Default.Range);
        try
        {
            var (text, classifiedSpansMutable) = await factory(range);

            classifiedSpansMutable.Sort(ClassifiedSpanComparer.Instance);

            var classifiedSpans = (IReadOnlyList<ClassifiedSpan>)classifiedSpansMutable;

            // Monaco Editor doesn't support multiline and overlapping spans.
            classifiedSpans = Classifier.ConvertMultiLineToSingleLineSpans(text, classifiedSpans);

            List<string>? converted = null;
            if (debug)
            {
                logger.LogDebug("Classified spans: {Spans}", classifiedSpans
                    .Select(s => $"{s.ClassificationType}[{text.ToString(s.TextSpan)}]")
                    .JoinToString(", "));
                converted = new(classifiedSpans.Count);
            }

            var bytes = Classifier.ConvertToLspFormat(text, classifiedSpans, converted);

            if (converted != null)
            {
                logger.LogDebug("Converted semantic tokens: {Tokens}", converted.JoinToString(", "));
            }

            string result = Convert.ToBase64String(bytes);

            logger.LogDebug("Got semantic tokens ({Bytes} bytes) for {DocPath}{Range} in {Milliseconds} ms", bytes.Length.SeparateThousands(), docPath, range.Stringify(), sw.ElapsedMilliseconds.SeparateThousands());

            return result;
        }
        catch (OperationCanceledException)
        {
            logger.LogDebug("Canceled completions for {DocPath}{Range} in {Time} ms", docPath, range.Stringify(), sw.ElapsedMilliseconds.SeparateThousands());

            return SemanticTokensUtil.CancelledResponse;
        }
    }

    /// <returns>
    /// JSON-serialized list of <see cref="MonacoCodeAction"/>s.
    /// We serialize here to avoid serializing twice unnecessarily
    /// (first on Worker to App interface, then on App to Monaco interface).
    /// </returns>
    /// <remarks>
    /// For inspiration, see <see href="https://github.com/dotnet/vscode-csharp/blob/4a83d86909df71ce209b3945e3f4696132cd3d45/src/omnisharp/features/codeActionProvider.ts"/>
    /// and <see href="https://github.com/dotnet/roslyn/blob/ad14335550de1134f0b5a59b6cd040001d0d8c8d/src/LanguageServer/Protocol/Handler/CodeActions/CodeActionHelpers.cs"/>
    /// </remarks>
    public async Task<string?> ProvideCodeActionsAsync(string modelUri, string? rangeJson, CancellationToken cancellationToken)
    {
        if (!TryGetDocument(modelUri, out var document))
        {
            return null;
        }

        var sw = Stopwatch.StartNew();
        var range = rangeJson is null ? null : JsonSerializer.Deserialize(rangeJson, BlazorMonacoJsonContext.Default.Range);
        try
        {
            var text = await document.GetTextAsync(cancellationToken);
            var lines = text.Lines;
            var span = range is null ? text.FullRange : range.ToSpan(lines);

            var result = (await document.GetCodeActionsAsync(span, cancellationToken)).ToImmutableArray();
            var time1 = sw.ElapsedMilliseconds;
            sw.Restart();

            var converted = await ToCodeActionsAsync(result, document, modelUris, cancellationToken);

            var json = JsonSerializer.Serialize(converted, BlazorMonacoJsonContext.Default.ImmutableArrayMonacoCodeAction);

            var time2 = sw.ElapsedMilliseconds;
            logger.LogDebug("Got code actions ({Count}) for {Range} in {Time1} + {Time2} ms", converted.Length, range.Stringify(), time1.SeparateThousands(), time2.SeparateThousands());

            return json;
        }
        catch (OperationCanceledException)
        {
            logger.LogDebug("Canceled code actions for {Range} in {Time} ms", range.Stringify(), sw.ElapsedMilliseconds.SeparateThousands());

            // `null` will be transformed into an exception at the front end.
            return null;
        }
    }

    internal static async Task<ImmutableArray<MonacoCodeAction>> ToCodeActionsAsync(
        ImmutableArray<RoslynCodeAction> codeActions,
        Document sourceDocument,
        ConditionalWeakTable<DocumentId, string> modelUris,
        CancellationToken cancellationToken)
    {
        var solution = sourceDocument.Project.Solution;
        var textDiffService = solution.Services.GetDocumentTextDifferencingService();

        var result = ImmutableArray.CreateBuilder<MonacoCodeAction>();

        foreach (var (prefix, codeAction) in flatten(null, codeActions))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var operations = await codeAction.GetOperationsAsync(solution, NullProgress<CodeAnalysisProgress>.Instance, cancellationToken);

            var edits = ImmutableArray.CreateBuilder<WorkspaceTextEdit>();
            bool supported = true;

            foreach (var operation in operations)
            {
                if (operation is not ApplyChangesOperation applyChangesOperation)
                {
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();

                var changes = applyChangesOperation.ChangedSolution.GetChanges(solution);
                var newSolution = await applyChangesOperation.ChangedSolution.WithMergedLinkedFileChangesAsync(solution, changes, cancellationToken);
                changes = newSolution.GetChanges(solution);

                var projectChanges = changes.GetProjectChanges().ToImmutableArray();

                // Monaco can only edit existing models; never offer part of a multi-document action.
                if (changes.GetAddedProjects().Any() || changes.GetRemovedProjects().Any() ||
                    projectChanges.Any(static pc =>
                        pc.GetAddedDocuments().Any() || pc.GetRemovedDocuments().Any() ||
                        pc.GetAddedAdditionalDocuments().Any() || pc.GetRemovedAdditionalDocuments().Any() ||
                        pc.GetAddedAnalyzerConfigDocuments().Any() || pc.GetRemovedAnalyzerConfigDocuments().Any() ||
                        pc.GetChangedAnalyzerConfigDocuments().Any()))
                {
                    supported = false;
                    break;
                }

                foreach (var documentId in projectChanges.SelectMany(pc =>
                    pc.GetChangedDocuments().Concat(pc.GetChangedAdditionalDocuments())))
                {
                    TextDocument? newDocument = newSolution.GetDocument(documentId) ?? newSolution.GetAdditionalDocument(documentId);
                    TextDocument? oldDocument = solution.GetDocument(documentId) ?? solution.GetAdditionalDocument(documentId);

                    if (oldDocument is null || newDocument is null ||
                        !modelUris.TryGetValue(newDocument.Id, out var newUri))
                    {
                        supported = false;
                        break;
                    }

                    cancellationToken.ThrowIfCancellationRequested();

                    var oldText = await oldDocument.GetTextAsync(cancellationToken);
                    IEnumerable<TextChange> textChanges = oldDocument is Document oldSource && newDocument is Document newSource
                        ? await textDiffService.GetTextChangesAsync(oldSource, newSource, cancellationToken)
                        : (await newDocument.GetTextAsync(cancellationToken)).GetTextChanges(oldText);

                    foreach (var textChange in textChanges)
                    {
                        edits.Add(new WorkspaceTextEdit
                        {
                            ResourceUri = newUri,
                            TextEdit = new()
                            {
                                Text = textChange.NewText ?? string.Empty,
                                Range = textChange.Span.ToRange(oldText.Lines),
                            },
                        });
                    }
                }

                if (!supported)
                {
                    break;
                }
            }

            if (supported && edits.Count != 0)
            {
                result.Add(new()
                {
                    Title = addPrefix(prefix, codeAction.Title),
                    Kind = MonacoCodeActionKind.QuickFix,
                    Edit = new()
                    {
                        Edits = edits.DrainToImmutable(),
                    },
                });
            }
        }

        return result.DrainToImmutable();

        static IEnumerable<(string? Prefix, RoslynCodeAction Action)> flatten(string? prefix, ImmutableArray<RoslynCodeAction> codeActions)
        {
            foreach (var codeAction in codeActions)
            {
                if (codeAction.NestedActions.IsDefaultOrEmpty)
                {
                    yield return (prefix, codeAction);
                    continue;
                }

                var nestedPrefix = addPrefix(prefix, codeAction.Title);
                foreach (var nestedCodeAction in flatten(nestedPrefix, codeAction.NestedActions))
                {
                    yield return nestedCodeAction;
                }
            }
        }

        static string addPrefix(string? prefix, string nested)
        {
            if (string.IsNullOrEmpty(prefix))
            {
                return nested;
            }

            return $"{prefix}: {nested}";
        }
    }

    /// <returns>
    /// Markdown or <see langword="null"/> if cancelled.
    /// </returns>
    /// <remarks>
    /// For inspiration, see <see href="https://github.com/dotnet/roslyn/blob/ad14335550de1134f0b5a59b6cd040001d0d8c8d/src/LanguageServer/Protocol/Handler/Hover/HoverHandler.cs#L26"/>.
    /// </remarks>
    public async Task<string?> ProvideHoverAsync(string modelUri, string positionJson, CancellationToken cancellationToken)
    {
        if (!TryGetDocument(modelUri, out var document))
        {
            return "";
        }

        var sw = Stopwatch.StartNew();
        var position = JsonSerializer.Deserialize(positionJson, BlazorMonacoJsonContext.Default.Position)!;
        try
        {
            var text = await document.GetTextAsync(cancellationToken);
            int caretPosition = text.Lines.GetPosition(position.ToLinePosition());
            await PrepareDocumentationAsync(document, cancellationToken);
            var quickInfoService = document.Project.Services.GetRequiredService<QuickInfoService>();
            var quickInfo = await quickInfoService.GetQuickInfoAsync(document, caretPosition, cancellationToken);
            if (quickInfo == null)
            {
                return "";
            }

            // Insert line breaks in between sections to ensure we get double spacing between sections.
            var tags = quickInfo.Sections.SelectMany(static s =>
                s.TaggedParts.Add(new TaggedText(TextTags.LineBreak, Environment.NewLine)));

            var markdown = MonacoConversions.GetMarkdown(tags, document.Project.Language);

            logger.LogDebug("Got hover ({Length}) for {Position} in {Time} ms", markdown.Length, position.Stringify(), sw.ElapsedMilliseconds.SeparateThousands());

            return markdown;
        }
        catch (OperationCanceledException)
        {
            logger.LogDebug("Canceled hover for {Position} in {Time} ms", position.Stringify(), sw.ElapsedMilliseconds.SeparateThousands());

            return null;
        }
    }

    private async Task PrepareDocumentationAsync(Document document, CancellationToken cancellationToken)
    {
        foreach (var error in await RefAssemblyMetadata.PrepareDocumentationAsync(
            document.Project.MetadataReferences,
            cancellationToken))
        {
            logger.LogWarning(error, "Failed to load package XML documentation.");
        }
    }

    /// <returns>
    /// JSON-serialized <see cref="SignatureHelp"/>.
    /// We serialize here to avoid serializing twice unnecessarily
    /// (first on Worker to App interface, then on App to Monaco interface).
    /// </returns>
    /// <remarks>
    /// For inspiration, see <see href="https://github.com/dotnet/roslyn/blob/ad14335550de1134f0b5a59b6cd040001d0d8c8d/src/LanguageServer/Protocol/Handler/SignatureHelp/SignatureHelpHandler.cs#L25"/>.
    /// </remarks>
    public async Task<string?> ProvideSignatureHelpAsync(string modelUri, string positionJson, string contextJson, CancellationToken cancellationToken)
    {
        if (!TryGetDocument(modelUri, out var document))
        {
            return "null";
        }

        var sw = Stopwatch.StartNew();
        var position = JsonSerializer.Deserialize(positionJson, BlazorMonacoJsonContext.Default.Position)!;
        try
        {
            await PrepareDocumentationAsync(document, cancellationToken);
            var text = await document.GetTextAsync(cancellationToken);
            int caretPosition = text.Lines.GetPosition(position.ToLinePosition());
            var context = JsonSerializer.Deserialize(contextJson, BlazorMonacoJsonContext.Default.SignatureHelpContext)!;
            var signatureHelp = await document.GetSignatureHelpAsync(caretPosition, context.ToReason(), context.TriggerCharacter, cancellationToken);
            var signatureHelpJson = JsonSerializer.Serialize(signatureHelp, BlazorMonacoJsonContext.Default.SignatureHelp);

            logger.LogDebug("Got signature help ({Length}) for {Position} in {Time} ms", signatureHelpJson.Length, position.Stringify(), sw.ElapsedMilliseconds.SeparateThousands());

            return signatureHelpJson;
        }
        catch (OperationCanceledException)
        {
            logger.LogDebug("Canceled signature help for {Position} in {Time} ms", position.Stringify(), sw.ElapsedMilliseconds.SeparateThousands());

            return null;
        }
    }

    /// <summary>
    /// Initializes a newly loaded input independently of cached output availability, without restoring packages.
    /// Reuses live state when this input has already been compiled with the same compiler selection.
    /// Without cached output, stored diagnostics are omitted even when the compiled state is reused.
    /// </summary>
    public Task OnInputLoadedAsync(CompilerConfiguration config, CompilationInput input, CompiledAssembly? cachedOutput)
    {
        var compilerSelectionMatches = compiler.CompilerSelection == config with { Configuration = null };
        if (compilerSelectionMatches &&
            compiler.LastResult is { Input: var compiledInput, Output: var compiledResult } && Equals(compiledInput, input))
        {
            return ApplyLastCompilationAsync(compiledResult.CompiledAssembly, restoreCompilerDiagnostics: cachedOutput is not null);
        }

        compilerDiagnostics = cachedOutput;
        includeHiddenDiagnostics = input.Preferences.IncludeHiddenDiagnostics;
        try
        {
            notFullyInitialized = !compilerSelectionMatches || !CompilerConfiguration.Empty.Equals(config);
            if (!notFullyInitialized)
            {
                var directives = FileLevelDirectiveParser.Instance.Parse(input.Inputs.Value
                    .Where(static source => source.FileName.IsCSharpFileName()));
                notFullyInitialized = directives.Any(static directive =>
                    directive is FileLevelDirective.Package or FileLevelDirective.Property);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Cannot inspect loaded input directives. Deferring live diagnostics until explicit compilation.");
            notFullyInitialized = true;
        }

        // Loaded inputs contain no live state; discard the previous snippet's references.
        return ApplyCompilationResultAsync(null);
    }

    public Task OnCompilationFinishedAsync(CompiledAssembly? expectedOutput = null)
    {
        return ApplyLastCompilationAsync(expectedOutput, restoreCompilerDiagnostics: true);
    }

    private Task ApplyLastCompilationAsync(CompiledAssembly? expectedOutput, bool restoreCompilerDiagnostics)
    {
        var lastCompilation = compiler.LastResult;

        if (expectedOutput is not null && !ReferenceEquals(expectedOutput, lastCompilation?.Output.CompiledAssembly))
        {
            logger.LogDebug("Ignoring notification for a superseded compilation.");
            return Task.CompletedTask;
        }

        var result = lastCompilation?.Output;
        compilerDiagnostics = restoreCompilerDiagnostics ? result?.CompiledAssembly : null;
        includeHiddenDiagnostics = lastCompilation?.Input.Preferences.IncludeHiddenDiagnostics ?? false;
        notFullyInitialized = false;
        return ApplyCompilationResultAsync(result);
    }

    private async Task ApplyCompilationResultAsync(LiveCompilationResult? result)
    {
        try
        {
            using var _ = await workspaceLock.LockAsync();
            compilationResult = result;
            runAnalyzers = result?.RunAnalyzers ?? false;

            // Modify the configuration project.
            UseCompilerAssemblies(result?.CompilerAssemblies);
            if (result is null &&
                GetProject(configuration: true).Documents.Any(document => modelUris.TryGetValue(document.Id, out var _)))
            {
                // Loaded configuration still needs built-in compiler APIs for completion and hover.
                UseCompilerAssemblies(await compilerAssemblyLoader.GetBuiltInCompilerAssembliesAsync());
            }

            // Modify the main project.
            {
                var project = GetProject(configuration: false);

                if (result?.CSharpParseOptions is { } parseOptions)
                {
                    project = project.WithParseOptions(parseOptions);
                }
                else
                {
                    project = project.WithParseOptions(Compiler.CreateDefaultParseOptions());
                }

                if (result?.CSharpCompilationOptions is { } options)
                {
                    project = project.WithCompilationOptions(options);
                }
                else
                {
                    defaultOutputKind = await GetDefaultOutputKindAsync(project);
                    project = project.WithCompilationOptions(Compiler.CreateDefaultCompilationOptions(defaultOutputKind));
                }

                if (!additionalSourceDocuments.IsDefaultOrEmpty)
                {
                    project = project.RemoveDocuments(additionalSourceDocuments);
                }

                if (result?.AdditionalSources is { IsDefaultOrEmpty: false } additionalSources)
                {
                    var additionalSourceDocumentBuilder = ImmutableArray.CreateBuilder<DocumentId>(additionalSources.Length);
                    foreach (var tree in additionalSources)
                    {
                        var document = project.AddDocument(
                            name: tree.FilePath,
                            text: tree.GetText(),
                            filePath: tree.FilePath);
                        additionalSourceDocumentBuilder.Add(document.Id);
                        project = document.Project;
                    }
                    additionalSourceDocuments = additionalSourceDocumentBuilder.DrainToImmutable();
                }
                else
                {
                    additionalSourceDocuments = [];
                }

                if (result?.ReferenceAssemblies is { } references)
                {
                    project = project.WithMetadataReferences(references);
                }
                else
                {
                    project = project.WithMetadataReferences(RefAssemblyMetadata.All);
                }

                var analyzerReferences = builtInAnalyzerReferences;
                var analyzerReference = result?.AnalyzerReference;
                if (result is null && !notFullyInitialized)
                {
                    // SDK extensions are embedded and do not require package restoration.
                    var alc = AssemblyLoadContext.GetLoadContext(typeof(LanguageServices).Assembly)
                        ?? AssemblyLoadContext.Default;
                    analyzerReference = AnalyzerLoader.Load(alc, SdkAnalyzerAssemblies.All, runAnalyzers, logger,
                        out var loadDiagnostics);
                    if (!loadDiagnostics.IsEmpty)
                    {
                        notFullyInitialized = true;
                        logger.LogWarning("Cannot load SDK extensions for input. Deferring live diagnostics until explicit compilation.");
                    }
                }

                if (analyzerReference is not null)
                {
                    if (!runAnalyzers)
                    {
                        analyzerReference = RoslynWorkspaceAccessors.CreateAnalyzerReference(
                            [], analyzerReference.GetGenerators(LanguageNames.CSharp), []);
                    }
                    analyzerReferences = analyzerReferences.Add(analyzerReference);
                }

                project = project.WithAnalyzerReferences(analyzerReferences);

                ApplyChanges(project.Solution);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to apply compilation state to the workspace.");
        }
    }

    private void UseCompilerAssemblies(IReadOnlyDictionary<string, AssemblyRecipe>? compilerAssemblies)
    {
        var project = GetProject(configuration: true);

        if (!additionalConfigurationReferences.IsDefault)
        {
            foreach (var reference in additionalConfigurationReferences)
            {
                project = project.RemoveMetadataReference(reference);
            }
        }

        if (compilerAssemblies is null)
        {
            additionalConfigurationReferences = default;
        }
        else
        {
            additionalConfigurationReferences = compilerAssemblies
                .SelectAsArray(MetadataReference (reference) => RefAssemblyMetadata.CreateCompilerReference(reference.Key, reference.Value));
            project = project.AddMetadataReferences(additionalConfigurationReferences);
        }

        ApplyChanges(project.Solution);
    }

    CompiledAssembly? ILanguageServices.CompilerCache => compilerDiagnostics;

    private void InvalidateCompilerCache()
    {
        compilerDiagnostics = null;
    }

    public async Task OnDidChangeWorkspaceAsync(ImmutableArray<ModelInfo> models, bool refresh)
    {
        if (!refresh) InvalidateCompilerCache();

        using var _ = await workspaceLock.LockAsync();

        var modelLookupByUri = models.ToDictionary(m => m.Uri);

        // Make sure our workspace matches `models`.
        foreach (DocumentId docId in GetDocumentIds())
        {
            if (modelUris.TryGetValue(docId, out string? modelUri))
            {
                // We have URI of this document, it's in our workspace.

                var doc = GetTextDocument(docId)!;
                if (modelLookupByUri.TryGetValue(modelUri, out ModelInfo? model))
                {
                    // The document is still present in `models`.

                    if ((doc is Document) != model.FileName.IsCSharpFileName() ||
                        (doc is not Document && doc.Name != model.FileName))
                    {
                        // Recreate documents when their kind or additional-file path changes.
                        modelLookupByUri[modelUri] = model with
                        {
                            NewContent = model.NewContent ?? (await doc.GetTextAsync()).ToString(),
                        };
                        modelUris.Remove(docId);
                        ApplyChanges(RemoveTextDocument(doc));
                        continue;
                    }

                    if (doc.Name != model.FileName)
                    {
                        ApplyChanges(UpdateDocumentFileInfo(workspace.CurrentSolution, docId, model.FileName));
                        doc = GetTextDocument(docId)!;
                    }

                    if (model.NewContent != null)
                    {
                        // The caller sets the content to reset the state.
                        ApplyChanges(WithTextDocumentText(doc, SourceText.From(model.NewContent, Encoding.UTF8)));
                    }
                }
                else
                {
                    // Document has been removed from `models`.
                    modelUris.Remove(docId);
                    ApplyChanges(RemoveTextDocument(doc));
                }

                // Mark this model URI as processed.
                modelLookupByUri.Remove(modelUri);
            }
            else
            {
                // We don't have URI of this document, it's not in our workspace, nothing to do.
            }
        }

        // Add new documents.
        foreach (var model in modelLookupByUri.Values)
        {
            var project = GetProject(configuration: model.IsConfiguration);
            TextDocument doc = model.FileName.IsCSharpFileName()
                ? project.AddDocument(
                    name: model.FileName,
                    text: model.NewContent ?? string.Empty,
                    filePath: model.FileName)
                    .WithSourceCodeKind(GetSourceCodeKind(model.FileName))
                : project.AddAdditionalDocument(
                    name: model.FileName,
                    text: SourceText.From(model.NewContent ?? string.Empty, Encoding.UTF8),
                    filePath: "/" + model.FileName);
            modelUris.Add(doc.Id, model.Uri);
            ApplyChanges(doc.Project.Solution);

            // If configuration is added, preload compiler assemblies so language services light up for it
            // even before the compilation finishes and provides us the actually used compiler assemblies
            // (in common scenarios they are the same assemblies; and in all cases, the CompilerProxy preloads
            // the assemblies we load here anyway to pass them to the compiler as builtInAssemblies).
            if (model.IsConfiguration && compilationResult?.CompilerAssemblies is null)
            {
                var compilerAssemblies = await compilerAssemblyLoader.GetBuiltInCompilerAssembliesAsync();
                UseCompilerAssemblies(compilerAssemblies);
            }
        }

        await UpdateOptionsIfNecessaryAsync();
    }

    private static Solution UpdateDocumentFileInfo(Solution solution, DocumentId docId, string fileName)
    {
        return solution
            .WithDocumentName(docId, fileName)
            .WithDocumentFilePath(docId, fileName)
            .WithDocumentSourceCodeKind(docId, GetSourceCodeKind(fileName));
    }

    private static Solution RemoveTextDocument(TextDocument document)
    {
        return document is Document
            ? document.Project.Solution.RemoveDocument(document.Id)
            : document.Project.Solution.RemoveAdditionalDocument(document.Id);
    }

    private static Solution WithTextDocumentText(TextDocument document, SourceText text)
    {
        return document is Document
            ? document.Project.Solution.WithDocumentText(document.Id, text)
            : document.Project.Solution.WithAdditionalDocumentText(document.Id, text);
    }

    private static SourceCodeKind GetSourceCodeKind(string fileName)
    {
        return fileName.IsCSharpFileName(out bool script) && script
            ? SourceCodeKind.Script
            : SourceCodeKind.Regular;
    }

    private async Task<OutputKind> GetDefaultOutputKindAsync(Project project)
    {
        // Match compiler inference: consider input documents, not additional generated sources.
        var sources = await project.Documents
            .Where(document => modelUris.TryGetValue(document.Id, out _))
            .SelectNonNullAsync(document => document.GetSyntaxTreeAsync());
        return Compiler.GetDefaultOutputKind(sources);
    }

    private async Task UpdateOptionsIfNecessaryAsync()
    {
        var project = GetProject(configuration: false);
        defaultOutputKind = await GetDefaultOutputKindAsync(project);
        if (project.CompilationOptions is { } options &&
            options.OutputKind != defaultOutputKind &&
            compilationResult?.CSharpCompilationOptions is null)
        {
            ApplyChanges(project.WithCompilationOptions(options.WithOutputKind(defaultOutputKind)).Solution);
        }
    }

    public async Task OnDidChangeModelContentAsync(string modelUri, ModelContentChangedEvent args)
    {
        using var _ = await workspaceLock.LockAsync();

        if (!TryGetTextDocument(modelUri, out var document))
        {
            logger.LogWarning("Document to change content of not found: {ModelUri}", modelUri);
            return;
        }

        InvalidateCompilerCache();

        var text = await document.GetTextAsync();

        // There might be changes that overlap, e.g., in an empty document,
        // write `Console` which also adds `using System;` and both these changes are at span [0..0).
        // Applying these changes sequentially solves the problem.
        foreach (var change in args.Changes.ToTextChanges())
        {
            text = text.WithChanges(change);
        }

        ApplyChanges(WithTextDocumentText(document, text));
        await UpdateOptionsIfNecessaryAsync();
    }

    private static readonly DiagnosticDataComparer s_diagnosticDataComparer = new(
        // The file path is not preserved (since we only gather diagnostics for a single file) and can differ slightly (e.g., leading slash).
        excludeFilePath: true,
        // Some IDE markers have downgraded info severity, so we exclude severity when comparing them with compiler markers.
        excludeSeverity: true);

    public async Task<ImmutableArray<MarkerData>> GetDiagnosticsAsync(string modelUri)
    {
        // Cached diagnostics need model identity even when live analysis is deferred.
        TryGetTextDocument(modelUri, out var document);

        var ideDiagnostics = !notFullyInitialized && document is not null
            ? await document.GetDiagnosticsAsync(runAnalyzers)
            : [];

        IEnumerable<CompilerDiagnosticData> compilerDiagnostics;
        if (this.compilerDiagnostics is { } compiled &&
            compiled.Diagnostics.Length > 0 &&
            CompiledAssembly.TryParseInputModelUri(modelUri, out var fileName))
        {
            compilerDiagnostics = compiled.GetDiagnosticsForFile(fileName,
                configuration: document?.Project.Id == configurationProjectId)
                .ExcludeHiddenDiagnostics();
        }
        else if (!notFullyInitialized && includeHiddenDiagnostics && document is Document sourceDocument)
        {
            // The IDE compiler analyzer excludes hidden diagnostics, so query the compiler directly.
            var model = await sourceDocument.GetSemanticModelAsync()
                ?? throw new InvalidOperationException($"Cannot obtain semantic model for '{sourceDocument.Name}'.");
            var suppressors = sourceDocument.Project.AnalyzerReferences
                .SelectMany(static reference => reference.GetAnalyzers(LanguageNames.CSharp))
                .OfType<DiagnosticSuppressor>()
                .ToImmutableArray<DiagnosticAnalyzer>();
            var diagnostics = suppressors.IsEmpty
                ? model.Compilation.GetDiagnostics()
                : await model.Compilation.WithAnalyzers(suppressors, sourceDocument.Project.AnalyzerOptions)
                    .GetAllDiagnosticsAsync();
            compilerDiagnostics = diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Hidden && !d.IsSuppressed &&
                    d.Location.SourceTree == model.SyntaxTree)
                .Select(static d => d.ToDiagnosticData(static _ => DiagnosticDataSeverity.Info))
                .Select(static d => new CompilerDiagnosticData(d, Unmapped: d.UnmappedStartLineNumber.HasValue));
        }
        else
        {
            compilerDiagnostics = [];
        }

        var filteredIdeDiagnostics = ideDiagnostics
            .Except(compilerDiagnostics.Select(static d => d.Data), s_diagnosticDataComparer);

        return compilerDiagnostics.Select(static d => d.ToMarkerData())
            .Concat(filteredIdeDiagnostics.Select(d => d.ToMarkerData(
                unmapped: d.UnmappedStartLineNumber.HasValue,
                // Info diagnostics from built-in IDE analyzers are suggestions not reported by compilation;
                // others (e.g., compiler or package analyzers) keep info severity to match compilation output.
                ideOnlyDiagnosticIds.Contains(d.Id) ? downgradeInfo : null)))
            .ToImmutableArray();

        static MarkerSeverity downgradeInfo(MarkerSeverity s)
        {
            return s switch
            {
                MarkerSeverity.Info => MarkerSeverity.Hint,
                _ => s,
            };
        }
    }

    private void ApplyChanges(Solution solution, [CallerMemberName] string memberName = "", [CallerLineNumber] int lineNumber = -1)
    {
        if (!workspace.TryApplyChanges(solution))
        {
            logger.LogWarning("Failed to apply changes to the workspace from '{Member}:{Line}'.", memberName, lineNumber);
        }
        else
        {
            logger.LogTrace("Successfully applied changes to the workspace from '{Member}:{Line}'.", memberName, lineNumber);
        }
    }

    private bool TryGetDocument(string modelUri, [NotNullWhen(returnValue: true)] out Document? document)
    {
        if (TryGetTextDocument(modelUri, out var textDocument) && textDocument is Document sourceDocument)
        {
            document = sourceDocument;
            return true;
        }

        document = null;
        return false;
    }

    private bool TryGetTextDocument(string modelUri, [NotNullWhen(returnValue: true)] out TextDocument? document)
    {
        var id = GetDocumentIds().FirstOrDefault(id =>
            modelUris.TryGetValue(id, out var uri) &&
            uri == modelUri);
        if (id != null)
        {
            document = GetTextDocument(id);
            return document != null;
        }

        document = null;
        return false;
    }

    private TextDocument? GetTextDocument(DocumentId id)
    {
        var solution = workspace.CurrentSolution;
        return solution.GetDocument(id) ?? solution.GetAdditionalDocument(id);
    }

    private IEnumerable<DocumentId> GetDocumentIds()
    {
        return workspace.CurrentSolution.Projects.SelectMany(p => p.DocumentIds.Concat(p.AdditionalDocumentIds));
    }

    private Project GetProject(bool configuration)
    {
        return workspace.CurrentSolution.GetProject(configuration ? configurationProjectId : projectId)!;
    }
}
