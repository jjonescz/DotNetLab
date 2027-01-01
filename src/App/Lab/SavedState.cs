using ProtoBuf;
using System.Collections.Frozen;

namespace DotNetLab.Lab;

static class WellKnownSlugs
{
    public static readonly FrozenDictionary<string, SavedState> ShorthandToState;
    public static readonly Dictionary<string, string> ShorthandToTitle;
    public static readonly FrozenDictionary<string, string> FullSlugToShorthand;

    static WellKnownSlugs()
    {
        IEnumerable<(string Shorthand, string Title, SavedState State)> entries =
        [
            ("csharp", "C#", SavedState.CSharp),
            ("razor", "Razor", SavedState.Razor),
            ("cshtml", "CSHTML", SavedState.Cshtml),
        ];

        ShorthandToState = entries.Select(t => KeyValuePair.Create(t.Shorthand, t.State)).ToFrozenDictionary();
        ShorthandToTitle = entries.Select(t => KeyValuePair.Create(t.Shorthand, t.Title)).ToDictionary();
        FullSlugToShorthand = entries
            .Select(static t => KeyValuePair.Create(Compressor.Compress(t.State), t.Shorthand))
            .ToFrozenDictionary();
    }
}

partial class Page
{
    private SavedState savedState = SavedState.Initial;
    private string? currentSlug;

    /// <summary>
    /// Only if this is true, edits to user preferences inside <see cref="savedState"/> will be preserved.
    /// This is true in initial clean state (when user preferences are loaded from local storage).
    /// This is false when loading a state from URL (so the shared snippet's settings don't override user preferences).
    /// </summary>
    private bool editingUserPreferences;

    [MemberNotNull(nameof(currentSlug))]
    private void RefreshCurrentSlug()
    {
        var uri = NavigationManager.ToAbsoluteUri(NavigationManager.Uri);
        currentSlug = uri.Fragment.TrimStart('#');
    }

    private async Task LoadStateFromUrlAsync()
    {
        if (currentSlug is null)
        {
            RefreshCurrentSlug();
        }

        var slug = currentSlug;

        var (state, loadPreferences) = slug switch
        {
            _ when string.IsNullOrWhiteSpace(slug) => (SavedState.Initial, true),
            _ when WellKnownSlugs.ShorthandToState.TryGetValue(slug, out var wellKnownState) => (wellKnownState, false),
            _ => (Compressor.Uncompress(slug), false),
        };

        // Sanitize the state to avoid crashes if possible
        // (anything can be in the user-provided URL hash,
        // but our app expects some invariants, like non-default ImmutableArrays).
        if (state.Inputs.IsDefault)
        {
            state = state with { Inputs = [] };
        }

        if (loadPreferences)
        {
            state = state.WithPreferences(SettingsService.CompilationPreferences);
        }

        // Load new inputs (don't change the actual Page fields yet while we do this async work
        // to avoid interference with SaveStateToUrlAsync).
        var newInputs = new List<Input>();
        var activeIndex = state.SelectedInputIndex;
        Input? firstInput = null;
        Input? activeInput = null;
        foreach (var (index, input) in state.Inputs.Index())
        {
            var model = await CreateModelAsync(input);
            Input inputModel = new(input.FileName, model) { NewContent = input.Text };
            newInputs.Add(inputModel);

            if (index == 0)
            {
                firstInput = inputModel;
            }

            if (index == activeIndex)
            {
                activeInput = inputModel;
            }
        }

        Input? newConfiguration;
        if (state.Configuration is { } savedConfiguration)
        {
            var input = InitialCode.Configuration.ToInputCode() with { Text = savedConfiguration };
            newConfiguration = new(input.FileName, await CreateModelAsync(input)) { NewContent = input.Text };
        }
        else
        {
            newConfiguration = null;
        }

        var selectInput = activeInput ?? firstInput;

        // Now change page fields without awaits.
        Input[] oldInputs;
        long revision;
        long loadId;
        using (Util.EnsureSync())
        {
            oldInputs = inputs.ToArray();
            inputs.Clear();
            inputs.AddRange(newInputs);
            configuration = newConfiguration;
            savedState = state;
            editingUserPreferences = loadPreferences;
            activeInputTabId = IndexToInputTabId(activeIndex);
            currentInput = selectInput;
            DisplayOutputType = savedState.SelectedOutputType;
            revision = MarkInputChanged();
            loadId = ++inputLoadId;
        }

        // Dispose old inputs.
        foreach (var input in oldInputs)
        {
            await input.DisposeAsync();
        }

        await NotifyWorkspaceChangedAsync(updateDiagnostics: false);

        // Edits invalidate cached output, but don't cancel initialization of the loaded snippet.
        if (loadId != inputLoadId)
        {
            return;
        }

        await LanguageServices.OnInputLoadedAsync(state.GetCompilerConfiguration(), state.ToCompilationInput(),
            cachedOutput: null, activeModelUri: selectInput?.Model.Uri, inputLoadId: loadId);

        if (loadId != inputLoadId)
        {
            return;
        }

        if (selectInput != null)
        {
            await inputEditor.SetModel(selectInput.Model);
        }

        // Try loading from cache.
        if (!await TryLoadFromTemplateCacheAsync(state, updateOutput: false, revision: revision) &&
            SettingsService.EnableCaching)
        {
            _ = TryLoadFromCacheAsync(state, updateOutput: true, revision: revision);
        }
        else
        {
            await UpdateOutputDisplayAsync(
                updateTimestampMode: OutputActionMode.Never,
                storeInCacheMode: OutputActionMode.Never);
        }

        // Load settings.
        await settings.LoadFromStateAsync(savedState);
    }

    private bool NavigateToSlug(string slug)
    {
        if (slug != currentSlug)
        {
            NavigationManager.NavigateTo(NavigationManager.BaseUri + "#" + slug, forceLoad: false);
            currentSlug = slug;
            return true;
        }

        return false;
    }

    internal async Task<SavedState> SaveStateToUrlAsync(Func<SavedState, SavedState>? updater = null, bool savePreferences = false)
    {
        // Always save the current editor texts.
        var inputsToSave = await getInputsAsync();
        var configurationToSave = configuration is null ? null : await configuration.Model.GetTextAsync();

        using (Util.EnsureSync())
        {
            var previousState = savedState;
            savedState = savedState with
            {
                Inputs = inputsToSave,
                Configuration = configurationToSave,
            };

            if (updater != null)
            {
                savedState = updater(savedState);
            }

            if (!Equals(previousState.ToCompilationInput(), savedState.ToCompilationInput()) ||
                previousState.GetCompilerConfiguration() != savedState.GetCompilerConfiguration())
            {
                MarkInputChanged();
            }
        }

        if (savePreferences && editingUserPreferences)
        {
            var preferences = savedState.GetPreferences();
            SettingsService.CompilationPreferences = preferences;
            await SettingsService.SaveAsync();
        }

        var newSlug = Compressor.Compress(savedState);

        if (WellKnownSlugs.FullSlugToShorthand.TryGetValue(newSlug, out var wellKnownSlug))
        {
            newSlug = wellKnownSlug;
        }

        NavigateToSlug(newSlug);

        return savedState;

        async Task<ImmutableArray<InputCode>> getInputsAsync()
        {
            using var _ = await inputsLock.LockAsync();
            var builder = ImmutableArray.CreateBuilder<InputCode>(inputs.Count);
            foreach (var (fileName, model) in inputs)
            {
                var text = await model.GetTextAsync();
                builder.Add(new() { FileName = fileName, Text = text });
            }
            return builder.ToImmutable();
        }
    }
}

/// <remarks>
/// <para>
/// This is currently not comparable because <see cref="Inputs"/> is an <see cref="ImmutableArray{T}"/>.
/// We would need to change it to <see cref="Sequence{T}"/> but also ensure that it still results in the same ProtoBuf encoding.
/// </para>
/// </remarks>
[ProtoContract]
internal sealed record SavedState
{
    private static readonly SavedState defaults = new SavedState()
    {
        RazorToolchain = RazorToolchain.SourceGeneratorOrInternalApi,
    }
    .WithPreferences(CompilationPreferences.Default);

    public static SavedState Initial => CSharp;

    public static SavedState CSharp { get; } = defaults with
    {
        Inputs = [InitialCode.CSharp.ToInputCode()],
        SelectedOutputType = "cs",
    };

    public static SavedState Razor { get; } = defaults with
    {
        Inputs = [InitialCode.Razor.ToInputCode(), InitialCode.RazorImports.ToInputCode()],
        SelectedOutputType = "gcs",
    };

    public static SavedState Cshtml { get; } = defaults with
    {
        Inputs = [InitialCode.Cshtml.ToInputCode()],
        SelectedOutputType = "gcs",
    };

    [ProtoMember(1)]
    public ImmutableArray<InputCode> Inputs { get; init; }

    [ProtoMember(8)]
    public int SelectedInputIndex { get; init; }

    [ProtoMember(9)]
    public string? SelectedOutputType { get; init; }

    [ProtoMember(10)]
    [Obsolete($"Use {nameof(RazorStrategy)} instead", error: true)]
    public string? GenerationStrategy
    {
        get => RazorStrategy == RazorStrategy.DesignTime ? "designTime" : null;
        init => RazorStrategy = value == "designTime" ? RazorStrategy.DesignTime : RazorStrategy.Runtime;
    }

    [ProtoMember(5)]
    public string? Configuration { get; init; }

    [ProtoMember(12)]
    public RazorToolchain RazorToolchain { get; init; }

    public RazorStrategy RazorStrategy { get; init; }

    [ProtoMember(21)]
    public SymbolDisplayKinds ShowSymbols { get; init; }

    [ProtoMember(17)]
    [Obsolete($"Use {nameof(ShowSymbols)} instead", error: true)]
    public bool LegacyShowSymbols
    {
        get => ShowSymbols.HasFlag(SymbolDisplayKinds.Public);
        init
        {
            if (value && ShowSymbols == SymbolDisplayKinds.None)
            {
                ShowSymbols = SymbolDisplayKinds.Public;
            }
        }
    }

    [ProtoMember(18)]
    public bool ShowOperations { get; init; }

    [ProtoMember(20)]
    public bool ShowBoundNodes { get; init; }

    [ProtoMember(22)]
    public bool ShowDeclarationDocument { get; init; }

    [ProtoMember(24)]
    public IlDisassembler IlDisassembler { get; init; }

    [ProtoMember(25)]
    public IlDasmCustomAttributeMode IlDasmCustomAttributeMode { get; init; }

    [ProtoMember(13)]
    public bool DecodeCustomAttributeBlobs { get; init; }

    [ProtoMember(14)]
    public bool ShowSequencePoints { get; init; }

    [ProtoMember(16)]
    public bool FullIl { get; init; }

    [ProtoMember(26)]
    public AsmDisassembler AsmDisassembler { get; init; }

    [ProtoMember(15)]
    public bool ExcludeSingleFileNameInDiagnostics { get; init; }

    [ProtoMember(19)]
    public bool IncludeHiddenDiagnostics { get; init; }

    [ProtoMember(23)]
    public bool RoslynTestDiagnosticFormat { get; init; }

    [ProtoMember(4)]
    public string? SdkVersion { get; init; }

    [ProtoMember(2)]
    public string? RoslynVersion { get; init; }

    [ProtoMember(6)]
    public BuildConfiguration RoslynConfiguration { get; init; }

    [ProtoMember(3)]
    public string? RazorVersion { get; init; }

    [ProtoMember(7)]
    public BuildConfiguration RazorConfiguration { get; init; }

    [ProtoMember(11)]
    public DateTime? Timestamp { get; init; }

    public bool HasDefaultCompilerConfiguration
    {
        get
        {
            return string.IsNullOrEmpty(RoslynVersion) &&
                string.IsNullOrEmpty(RazorVersion) &&
                string.IsNullOrEmpty(Configuration);
        }
    }

    public CompilerConfiguration GetCompilerConfiguration()
    {
        return new()
        {
            Configuration = Configuration,
            RoslynVersion = RoslynVersion,
            RoslynConfiguration = RoslynConfiguration,
            RazorVersion = RazorVersion,
            RazorConfiguration = RazorConfiguration,
        };
    }

    /// <summary>
    /// Trims down to a state that is important for compilation output.
    /// Used as cache key in <see cref="InputOutputCache"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="Timestamp"/> is included as well, albeit not important for compilation per se,
    /// it is used to allow different users having the same input and get a unique cache key
    /// (because the cache does not allow overwriting cache entries
    /// to prevent anyone changing already shared snippet outputs).
    /// </remarks>
    public SavedState ToCacheKey()
    {
        return this with
        {
            SelectedInputIndex = 0,
            SelectedOutputType = null,
            SdkVersion = null,
        };
    }

    public string ToCacheSlug()
    {
        return Compressor.Compress(ToCacheKey());
    }

    public CompilationInput ToCompilationInput()
    {
        return new(Inputs)
        {
            Configuration = Configuration,
            RazorToolchain = RazorToolchain,
            RazorStrategy = RazorStrategy,
            Preferences = GetPreferences(),
        };
    }

    public bool NeedsRecompileAfterPreferencesChange(
        CompilationInput compiledInput,
        CompilerConfiguration compiledConfiguration)
    {
        var currentInput = ToCompilationInput();
        return currentInput.Preferences != compiledInput.Preferences &&
            currentInput with { Preferences = compiledInput.Preferences } == compiledInput &&
            GetCompilerConfiguration() == compiledConfiguration;
    }

    public CompilationPreferences GetPreferences()
    {
        return new()
        {
            ShowSymbolKinds = ShowSymbols,
            ShowOperations = ShowOperations,
            ShowBoundNodes = ShowBoundNodes,
            ShowDeclarationDocument = ShowDeclarationDocument,
            IlDisassembler = IlDisassembler,
            IlDasmCustomAttributeMode = IlDasmCustomAttributeMode,
            DecodeCustomAttributeBlobs = DecodeCustomAttributeBlobs,
            ShowSequencePoints = ShowSequencePoints,
            FullIl = FullIl,
            AsmDisassembler = AsmDisassembler,
            ExcludeSingleFileNameInDiagnostics = ExcludeSingleFileNameInDiagnostics,
            IncludeHiddenDiagnostics = IncludeHiddenDiagnostics,
            RoslynTestDiagnosticFormat = RoslynTestDiagnosticFormat,
        };
    }

    public SavedState WithPreferences(CompilationPreferences preferences)
    {
        return this with
        {
            ShowSymbols = preferences.ShowSymbolKinds,
            ShowOperations = preferences.ShowOperations,
            ShowBoundNodes = preferences.ShowBoundNodes,
            ShowDeclarationDocument = preferences.ShowDeclarationDocument,
            IlDisassembler = preferences.IlDisassembler,
            IlDasmCustomAttributeMode = preferences.IlDasmCustomAttributeMode,
            DecodeCustomAttributeBlobs = preferences.DecodeCustomAttributeBlobs,
            ShowSequencePoints = preferences.ShowSequencePoints,
            FullIl = preferences.FullIl,
            AsmDisassembler = preferences.AsmDisassembler,
            ExcludeSingleFileNameInDiagnostics = preferences.ExcludeSingleFileNameInDiagnostics,
            IncludeHiddenDiagnostics = preferences.IncludeHiddenDiagnostics,
            RoslynTestDiagnosticFormat = preferences.RoslynTestDiagnosticFormat,
        };
    }

    public static SavedState From(CompilationInput input)
    {
        return new SavedState()
        {
            Inputs = input.Inputs,
            Configuration = input.Configuration,
            RazorToolchain = input.RazorToolchain,
            RazorStrategy = input.RazorStrategy,
        }
        .WithPreferences(input.Preferences);
    }
}
