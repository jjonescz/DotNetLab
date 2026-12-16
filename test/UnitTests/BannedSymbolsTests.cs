using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace DotNetLab;

[TestClass]
public sealed class BannedSymbolsTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    public void BannedSymbols_AllResolve()
    {
        string? repoRoot = null;
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Join(directory.FullName, "DotNetLab.slnx")))
            {
                repoRoot = directory.FullName;
                break;
            }
        }

        Assert.IsNotNull(repoRoot);
        var bannedSymbolsPath = Path.Join(repoRoot, "test", "UnitTests", "BannedSymbols.txt");
        var lines = File.ReadAllLines(bannedSymbolsPath)
            .Where(static line => !string.IsNullOrWhiteSpace(line) && !line.TrimStart().StartsWith('#'))
            .ToArray();
        Assert.IsNotEmpty(lines);

        var compilation = CSharpCompilation.Create(
            typeof(BannedSymbolsTests).Assembly.GetName().Name,
            references: [.. RefAssemblyMetadata.All, MetadataReference.CreateFromFile(typeof(CompiledFileOutput).Assembly.Location)]);

        foreach (var line in lines)
        {
            var id = line.Split(';', 2)[0].Trim();
            var symbols = DocumentationCommentId.GetSymbolsForDeclarationId(id, compilation);
            TestContext.WriteLine($"{id} -> {string.Join(", ", symbols.Select(static s => s.ToDisplayString()))}");
            Assert.IsNotEmpty(symbols, $"Banned symbol '{id}' did not resolve to any symbol.");
        }
    }
}
