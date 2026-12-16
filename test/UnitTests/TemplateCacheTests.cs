using AwesomeAssertions;
using DotNetLab.Lab;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;

namespace DotNetLab;

[TestClass]
public sealed class TemplateCacheTests
{
    private static readonly TemplateCache cache = new();

    public required TestContext TestContext { get; set; }

    [TestMethod]
    public void NumberOfEntries()
    {
        var count = 3;
        Assert.HasCount(count, cache.Entries);
        Assert.AreEqual(count, GetKeys().Distinct().Count());
    }

    [TestMethod]
    [DynamicData(nameof(GetKeysAsObjects))]
    public async Task UpToDate(string key)
    {
        var entry = cache.Entries.Single(e => e.Name == key);
        var (_, input, embeddedJsonFactory) = entry;

        // Compile to get the output corresponding to a template input.
        var services = WorkerServices.CreateTest(TestContext);
        var compiler = services.GetRequiredService<CompilerProxy>();
        var actualOutput = await compiler.CompileAsync(input);

        // Expand all lazy outputs.
        var allOutputs = actualOutput.Files.Values.SelectMany(f => f.Outputs)
            .Concat(actualOutput.GlobalOutputs);
        foreach (var output in allOutputs)
        {
#pragma warning disable RS0030 // Do not use banned APIs - snapshot verification tests low-level output expansion and serialization
            string? value;
            try
            {
                value = (await output.LoadAsync(new() { StripExceptionStackTrace = true })).Text;
            }
            catch (Exception ex)
            {
                value = $"{ex.GetType()}: {ex.Message}";
                output.SetEagerText(value);
            }

            Assert.IsNotNull(value);
            Assert.AreEqual(value, output.Text);
#pragma warning restore RS0030
        }

        Assert.IsTrue(cache.TryGetOutput(SavedState.From(input), out _, out var expectedOutput));

        // Code generation depends on system new line sequence, so continue only on systems where new line is '\n'.
        if (Environment.NewLine is not "\n")
        {
            Assert.Inconclusive($"""
                Only "\n" is supported, got {SymbolDisplay.FormatPrimitive(Environment.NewLine, quoteStrings: true, useHexadecimalNumbers: false)}.
                """);
        }

        TestContext.WriteLine($"Test run directory: {TestContext.TestRunDirectory}");
        var repoRoot = findRepoRoot(TestContext.TestRunDirectory);
        Assert.IsNotNull(repoRoot);
        TestContext.WriteLine($"Repo root: {repoRoot}");
        var snapshotDirectory = Path.Join(repoRoot, "eng", "BuildTools", "snapshots");
        TestContext.WriteLine($"Snapshot directory: {snapshotDirectory}");

        // Compare on-disk snapshot with expected snapshot from memory.
        var actualNode = JsonSerializer.SerializeToNode(actualOutput, WorkerJsonContext.Default.CompiledAssembly)!.AsObject();
        var actualSnapshot = Snapshot.LoadFromJson(key, actualNode);
        var expectedSnapshot = Snapshot.LoadFromDisk(key, snapshotDirectory);
        bool match = expectedSnapshot.Equals(actualSnapshot);
        if (!match)
        {
            // If snapshots don't match, regenerate.
            TestContext.WriteLine($"Regenerating snapshot '{expectedSnapshot}' -> '{actualSnapshot}' at '{snapshotDirectory}'.");
            actualSnapshot.SaveToDisk(snapshotDirectory);
        }
        else
        {
            TestContext.WriteLine($"Expected snapshot '{expectedSnapshot}' at '{snapshotDirectory}' matches actual '{actualSnapshot}'.");
        }

        // Check that snapshot API works.
        var actualSnapshotJson = actualSnapshot.ToJson().ToJsonString();
        var expectedSnapshotJson = expectedSnapshot.ToJson().ToJsonString();
        actualSnapshotJson.Should().Be(expectedSnapshotJson);

        // Compare JSONs.
        var embeddedJson = Encoding.UTF8.GetString(embeddedJsonFactory());
        embeddedJson.Should().Be(actualSnapshotJson);

        // Compare the objects.
        actualOutput.Should().BeEquivalentTo(expectedOutput);

        // Do this last because errors from above assertions would be better.
        match.Should().BeTrue();

        static string? findRepoRoot(string? directory)
        {
            while (directory != null && !File.Exists(Path.Join(directory, "DotNetLab.slnx")))
            {
                directory = Path.GetDirectoryName(directory);
            }

            return directory;
        }
    }

    public static IEnumerable<string> GetKeys()
    {
        return cache.Entries.Select(static entry => entry.Name);
    }

    public static IEnumerable<object[]> GetKeysAsObjects()
    {
        foreach (var key in GetKeys())
        {
            yield return new object[] { key };
        }
    }
}
