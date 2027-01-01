using Microsoft.CodeAnalysis;
using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DotNetLab;

internal static class RefAssemblyMetadata
{
    private const string compilerDocumentationResourcePrefix = "compiler-doc:";
    private static readonly Lazy<ImmutableArray<PortableExecutableReference>> all = new(() => Create(RefAssemblies.All));
    private static readonly ConditionalWeakTable<MetadataReference, AsyncDocumentationProvider> asyncDocumentationProviders = new();
    private static readonly FrozenSet<string> compilerDocumentationResourceNames =
        typeof(RefAssemblyMetadata).Assembly.GetManifestResourceNames().ToFrozenSet(StringComparer.Ordinal);

    public static ImmutableArray<PortableExecutableReference> All => all.Value;

    public static ImmutableArray<PortableExecutableReference> Create(ImmutableArray<AssemblyRecipe> assemblies)
    {
        var builder = ImmutableArray.CreateBuilder<PortableExecutableReference>(assemblies.Length);

        foreach (var assembly in assemblies)
        {
            var documentation = assembly.Documentation?.Value switch
            {
                null => null,
                byte[] bytes => XmlDocumentationProvider.CreateFromBytes(bytes),
                EmbeddedResource resource => new ManifestResourceDocumentationProvider(resource.Name, resource.Assembly),
                Func<Task<ImmutableArray<byte>>> loader => new AsyncDocumentationProvider(loader),
                _ => throw new NotSupportedException($"Unsupported documentation type: {assembly.Documentation.Value.GetType()}"),
            };

            assembly.EnsureDllFormat(WebcilUtil.Instance);

#pragma warning disable CA2000 // Dispose objects before losing scope - ownership transferred to the reference
            var metadata = AssemblyMetadata.CreateFromByteArraySource(assembly.Data.Bytes);
#pragma warning restore CA2000

            var reference = metadata.GetReference(documentation, filePath: assembly.FileName, display: assembly.FileName);

            if (documentation is AsyncDocumentationProvider asyncDocumentation)
            {
                asyncDocumentationProviders.Add(reference, asyncDocumentation);
            }

            builder.Add(reference);
        }

        return builder.DrainToImmutable();
    }

    public static PortableExecutableReference CreateCompilerReference(string assemblyName, AssemblyRecipe source)
    {
        Debug.Assert(source.Documentation is null);

        source.EnsureDllFormat(WebcilUtil.Instance);

#pragma warning disable CA2000 // Dispose objects before losing scope - ownership transferred to the reference
        var metadata = AssemblyMetadata.CreateFromByteArraySource(source.Data.Bytes);
#pragma warning restore CA2000

        var assemblyPath = source.Data.Bytes.TryGetFilePath();

        return metadata.GetReference(
            documentation: createDocumentationProvider(assemblyPath),
            filePath: assemblyPath ?? source.FileName,
            display: source.FileName);

        DocumentationProvider? createDocumentationProvider(string? assemblyPath = null)
        {
            if (assemblyPath is not null && findDocumentationPath(assemblyPath) is { } documentationPath)
            {
                return XmlDocumentationProvider.CreateFromFile(documentationPath);
            }

            var resourceName = compilerDocumentationResourcePrefix + assemblyName;
            return compilerDocumentationResourceNames.Contains(resourceName)
                ? new ManifestResourceDocumentationProvider(resourceName, typeof(RefAssemblyMetadata).Assembly)
                : null;
        }

        static string? findDocumentationPath(string assemblyPath)
        {
            var expectedPath = Path.ChangeExtension(assemblyPath, ".xml");
            if (File.Exists(expectedPath))
            {
                return expectedPath;
            }

            var directory = Path.GetDirectoryName(assemblyPath) is { Length: > 0 } directoryPath
                ? directoryPath
                : Directory.GetCurrentDirectory();
            var expectedFileName = Path.GetFileName(expectedPath);
            return Directory.EnumerateFiles(directory)
                .FirstOrDefault(path => string.Equals(
                    Path.GetFileName(path),
                    expectedFileName,
                    StringComparison.OrdinalIgnoreCase));
        }
    }

    public static async Task<ImmutableArray<Exception>> PrepareDocumentationAsync(
        IEnumerable<MetadataReference> references,
        CancellationToken cancellationToken)
    {
        var tasks = references
            .Select(reference => asyncDocumentationProviders.TryGetValue(reference, out var provider)
                ? provider.PrepareAsync(cancellationToken)
                : Task.FromResult<Exception?>(null));
        return (await Task.WhenAll(tasks))
            .SelectNonNull(static error => error)
            .ToImmutableArray();
    }

    private sealed class AsyncDocumentationProvider(Func<Task<ImmutableArray<byte>>> loader) : XmlDocumentationProvider
    {
        private ImmutableArray<byte> bytes;

        public async Task<Exception?> PrepareAsync(CancellationToken cancellationToken)
        {
            if (!bytes.IsDefault)
            {
                return null;
            }

            try
            {
                bytes = await loader().WaitAsync(cancellationToken);
                return null;
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                return ex;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        protected override string? GetDocumentationForSymbol(
            string documentationMemberID,
            CultureInfo preferredCulture,
            CancellationToken cancellationToken = default)
        {
            return bytes.IsDefault
                ? string.Empty
                : base.GetDocumentationForSymbol(documentationMemberID, preferredCulture, cancellationToken);
        }

        protected override Stream GetSourceStream(CancellationToken cancellationToken)
        {
            return new MemoryStream(ImmutableCollectionsMarshal.AsArray(bytes)!, writable: false);
        }

        public override bool Equals(object? obj) => ReferenceEquals(this, obj);

        public override int GetHashCode() => RuntimeHelpers.GetHashCode(this);
    }

    private sealed class ManifestResourceDocumentationProvider(
        string resourceName,
        System.Reflection.Assembly? resourceAssembly = null) : XmlDocumentationProvider
    {
        private string ResourceName { get; } = resourceName;
        private System.Reflection.Assembly ResourceAssembly { get; } = resourceAssembly ?? typeof(RefAssemblies).Assembly;

        protected override Stream GetSourceStream(CancellationToken cancellationToken)
        {
            return ResourceAssembly.GetManifestResourceStream(ResourceName)
                ?? throw new InvalidOperationException($"Did not find resource '{ResourceName}'.");
        }

        public override bool Equals(object? obj)
        {
            return obj is ManifestResourceDocumentationProvider other &&
                ResourceName == other.ResourceName &&
                ResourceAssembly == other.ResourceAssembly;
        }

        public override int GetHashCode() => HashCode.Combine(ResourceName, ResourceAssembly);
    }
}

public readonly struct RefAssemblyList
{
    public required ImmutableArray<PortableExecutableReference> Metadata { get; init; }
    public required ImmutableArray<AssemblyRecipe> Assemblies { get; init; }

    public RefAssemblyList AddDiscardingDuplicates(RefAssemblyList another)
    {
        if (another.Metadata.IsDefaultOrEmpty && another.Assemblies.IsDefaultOrEmpty)
        {
            return this;
        }

        if (another.Metadata.Length != another.Assemblies.Length)
        {
            throw new InvalidOperationException(
                $"Expected ref assembly and metadata lists to have the same length but found " +
                $"{another.Metadata.Length} and {another.Assemblies.Length}.");
        }

        var existingNames = Assemblies
            .Select(a => a.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var metadataBuilder = Metadata.ToBuilder(additionalCapacity: another.Metadata.Length);
        var assembliesBuilder = Assemblies.ToBuilder(additionalCapacity: another.Assemblies.Length);

        for (int i = 0; i < another.Assemblies.Length; i++)
        {
            var assembly = another.Assemblies[i];
            if (existingNames.Contains(assembly.Name))
            {
                continue; // Skip duplicates
            }

            metadataBuilder.Add(another.Metadata[i]);
            assembliesBuilder.Add(assembly);
        }

        return new()
        {
            Metadata = metadataBuilder.DrainToImmutable(),
            Assemblies = assembliesBuilder.DrainToImmutable(),
        };
    }
}
