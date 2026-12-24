using DotNetLab.Lab;

namespace DotNetLab;

[TestClass]
public sealed class PageTests
{
    [TestMethod]
    public void PreferencesChangeNeedsRecompile()
    {
        var compiledState = SavedState.CSharp;
        var currentState = compiledState.WithPreferences(
            compiledState.GetPreferences() with { ShowOperations = true });

        Assert.IsTrue(NeedsRecompileAfterPreferencesChange(currentState, compiledState));
    }

    [TestMethod]
    public void MatchingPreferencesDoNotNeedRecompile()
    {
        var state = SavedState.CSharp;

        Assert.IsFalse(NeedsRecompileAfterPreferencesChange(state, state));
    }

    [TestMethod]
    public void InputChangeDoesNotNeedAutomaticRecompile()
    {
        var compiledState = SavedState.CSharp;
        var currentState = compiledState
            .WithPreferences(compiledState.GetPreferences() with { ShowOperations = true })
            with
        {
            Inputs =
            [
                compiledState.Inputs[0] with { Text = "System.Console.WriteLine(\"changed\");" },
            ],
        };

        Assert.IsFalse(NeedsRecompileAfterPreferencesChange(currentState, compiledState));
    }

    [TestMethod]
    public void CompilerConfigurationChangeDoesNotNeedAutomaticRecompile()
    {
        var compiledState = SavedState.CSharp;
        var currentState = compiledState
            .WithPreferences(compiledState.GetPreferences() with { ShowOperations = true })
            with
        {
            RoslynConfiguration = BuildConfiguration.Debug,
        };

        Assert.IsFalse(NeedsRecompileAfterPreferencesChange(currentState, compiledState));
    }

    private static bool NeedsRecompileAfterPreferencesChange(
        SavedState currentState,
        SavedState compiledState)
    {
        return currentState.NeedsRecompileAfterPreferencesChange(
            compiledState.ToCompilationInput(),
            compiledState.GetCompilerConfiguration());
    }
}
