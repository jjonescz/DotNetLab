using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Classification;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System.Collections;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DotNetLab;

public sealed class TreeFormatter
{
    public sealed record Options
    {
        public static Options Default { get; } = new();

        public bool DisplayPropertiesWithDefaultValue { get; init; }
        public SymbolDisplayKinds ShowSymbols { get; init; }
        public bool ExcludeOperations { get; init; }
        public bool ExcludeBoundNodes { get; init; }
        public bool ThrowExceptions { get; init; }
    }

    public Result Format(SemanticModel model, object? obj, Options options)
    {
        var compilation = model.Compilation;
        var writer = new Writer();
        var seenObjects = new Dictionary<object, TextSpan>(ObjectEqualityComparer.Instance);

        format(obj, null, []);

        return writer.Build();

        void format(object? obj, RefSafetyAnalysisAccessor? refSafetyAnalysis, ImmutableHashSet<object> ancestorTags, bool shouldMap = true)
        {
            var childTags = ancestorTags;

            if (obj is SyntaxNodeOrToken nodeOrToken)
            {
                obj = nodeOrToken.AsNode() ?? (object)nodeOrToken.AsToken();
            }

            var type = obj?.GetType();

            if (type != null)
            {
                Debug.Assert(obj != null);

                if (type.IsEnum)
                {
                    writer.WriteLine(obj.ToString(), ClassificationTypeNames.EnumMemberName);
                    return;
                }
            }

            if (formatPrimitive(obj) is { } formatted)
            {
                writer.WriteLine(formatted,
                    formatted.StartsWith('"')
                    ? ClassificationTypeNames.StringLiteral
                    : formatted is [{ } c, ..] && char.IsAsciiDigit(c)
                    ? ClassificationTypeNames.NumericLiteral
                    : ClassificationTypeNames.Keyword);
                return;
            }

            Debug.Assert(type != null && obj != null);

            if (isDefaultValueTypeInstance(obj, type))
            {
                writer.WriteLine("default", ClassificationTypeNames.Keyword);
                return;
            }

            if (obj is TextSpan textSpan)
            {
                using var localMap = writer.StartMap(shouldMap ? textSpan : default);
                writer.WriteLine(textSpan.ToString(), ClassificationTypeNames.NumericLiteral);
                return;
            }

            using var map = writer.StartMap(shouldMap ? getSpan(obj, type) : default);

            string? kindText = null;

            var headline = writer.StartMeasurement();

            if (isKnownCollection(obj, type, out int length, out var propertyFilter))
            {
                writer.Write("[", ClassificationTypeNames.Punctuation);
                writer.Write(length, ClassificationTypeNames.NumericLiteral);
                writer.Write("]", ClassificationTypeNames.Punctuation);

                headline.Stop();

                writer.WriteLine();
            }
            else
            {
                writer.Write(type.Name, type.IsValueType ? ClassificationTypeNames.StructName : ClassificationTypeNames.ClassName);

                headline.Stop();

                // Display kind as part of the type.
                if (type.IsValueType && (kindText = getKindText(obj, type)) != null)
                {
                    writer.Write("(", ClassificationTypeNames.Punctuation);
                    writer.Write(kindText, ClassificationTypeNames.EnumMemberName);
                    writer.Write(")", ClassificationTypeNames.Punctuation);
                }

                if (obj is ISymbol { Name: { } symbolName } ||
                    RoslynAccessors.TryGetInternalSymbolName(obj, out symbolName))
                {
                    writer.Write(" ", ClassificationTypeNames.WhiteSpace);
                    writer.Write(formatPrimitive(symbolName), ClassificationTypeNames.StringLiteral);
                }

                writer.WriteLine();
            }

            var headlineSpan = headline.GetSpan();

            using var scope = writer.TryNest();
            if (!scope.Success)
            {
                return;
            }

            if (!type.IsValueType)
            {
                if (seenObjects.TryGetValue(obj, out var existingSpan))
                {
                    writer.GoToDefinition(headlineSpan, existingSpan);
                    return;
                }

                seenObjects.Add(obj, headlineSpan);
            }

            var modelForBoundRoot = options.ExcludeBoundNodes || compilation is not CSharpCompilation
                ? null
                : model.GetMemberSemanticModel(obj as SyntaxNode);

            if (modelForBoundRoot is not null)
            {
                if (!DotNetLab.Util.TryAdd(ref childTags, modelForBoundRoot))
                {
                    // If the bound root was already displayed in a parent, hide it here.
                    modelForBoundRoot = null;
                }
                else
                {
                    try
                    {
                        // Create ref safety analysis for each "root" node, such as a method or a field initializer.
                        refSafetyAnalysis = RefSafetyAnalysisAccessor.TryCreate(compilation, modelForBoundRoot);
                    }
                    catch when (!options.ThrowExceptions) { }
                }
            }

            List<PropertyLike> properties =
            [
                // .GetBoundRoot()
                .. PropertyLike.Create(options, modelForBoundRoot, nameof(RoslynAccessors.GetBoundRoot), static (model) => model.GetBoundRoot()),

                // .GetValEscape()
                .. PropertyLike.Create(options, refSafetyAnalysis, nameof(RefSafetyAnalysisAccessor.GetValEscape), (analysis) => analysis.GetValEscape(obj)),

                // .GetRefEscape()
                .. PropertyLike.Create(options, refSafetyAnalysis, nameof(RefSafetyAnalysisAccessor.GetRefEscape), (analysis) => analysis.GetRefEscape(obj)),

                // .GetOperation()
                .. PropertyLike.Create(options, obj as SyntaxNode, nameof(model.GetOperation), (node) => model.GetOperation(node)),

                // .GetDeclaredSymbol()
                .. PropertyLike.Create(options, obj as SyntaxNode, nameof(ModelExtensions.GetDeclaredSymbol), (node) => model.GetDeclaredSymbol(node)),

                // .GetSymbolInfo()
                .. PropertyLike.Create(options, obj as SyntaxNode, nameof(ModelExtensions.GetSymbolInfo), (node) => model.GetSymbolInfo(node)),

                // .GetImplicitInterfaceImplementations()
                .. PropertyLike.Create(options, obj is ISymbol s && s.CanHaveImplicitInterfaceImplementations() ? s : null, nameof(CodeAnalysisUtil.GetImplicitInterfaceImplementations), (symbol) => symbol.GetImplicitInterfaceImplementations()),

                // .GetMembers() on source INamespaceOrTypeSymbol
                .. PropertyLike.Create(options, obj is INamespaceOrTypeSymbol t && t.DeclaringSyntaxReferences.Length != 0 ? t : null, nameof(INamespaceOrTypeSymbol.GetMembers), (type) => type.GetMembers()),

                // .GetMembers() on source NamespaceOrTypeSymbol
                .. PropertyLike.Create(options, RoslynAccessors.TryGetSourceInternalSymbolGetMembers(obj), nameof(INamespaceOrTypeSymbol.GetMembers), static f => f()),

                // .GetInterceptableLocation()
                .. PropertyLike.Create(options, compilation is CSharpCompilation ? obj as InvocationExpressionSyntax : null, nameof(Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetInterceptableLocation), (node) => model.GetInterceptableLocation(node)),

                // .UnderlyingSymbol
                .. PropertyLike.CreateIfNotNull(options, !options.ShowSymbols.HasFlag(SymbolDisplayKinds.Internal) ? null : type.GetProperty("UnderlyingSymbol", BindingFlags.Instance | BindingFlags.NonPublic)),

                // Public instance properties
                .. type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                    // Explicitly implemented properties of public interfaces
                    .Concat(type.GetInterfaces()
                        .Where(t => t.IsPublic)
                        .SelectMany(i => i.GetProperties()))
                    .DistinctBy(p => p.Name, StringComparer.Ordinal)
                    .Where(p => propertyFilter(p.Name) && p.GetIndexParameters().Length == 0)
                    .Select(p => PropertyLike.Create(options, p)),

                // Public instance fields
                // We display this after properties so .Syntax (a field) of BoundNode is displayed after child BoundNode properties (like .Expression)
                // and hence cursor syncing finds the deepest syntax node (which is associated to the most specific bound node) first.
                .. type.GetFields(BindingFlags.Instance | BindingFlags.Public)
                    .Where(f => propertyFilter(f.Name))
                    .Select(f => PropertyLike.Create(options, f)),

                // .GetStructure()
                .. type.GetMethods(BindingFlags.Instance | BindingFlags.Public)
                    .Where(m => propertyFilter(m.Name) &&
                        m.Name is nameof(SyntaxTrivia.GetStructure) &&
                        m.ReturnType != typeof(void) && m.GetParameters() is [])
                    .Select(m => PropertyLike.Create(options, m)),
            ];

            var isCollection = asCollection(obj, type, out var enumerable, out var compactCollection);

            if (properties.Count != 0)
            {
                // Hide less interesting properties in a subgroup.
                if (isCollection)
                {
                    displaySubgroup(properties);
                    properties = [];
                }
                else if (hasMoreInterestingProperties(obj))
                {
                    var subgroup = new List<PropertyLike>();

                    for (int i = properties.Count - 1; i >= 0; i--)
                    {
                        var property = properties[i];

                        if (!isMoreInterestingProperty(type, property))
                        {
                            subgroup.Add(property);
                            properties.RemoveAt(i);
                        }
                    }

                    displaySubgroup(subgroup);
                }

                displayProperties(properties);
            }

            if (enumerable != null)
            {
                try
                {
                    foreach (var item in enumerable)
                    {
                        format(item, refSafetyAnalysis, childTags);
                    }
                }
                catch (Exception ex) when (!options.ThrowExceptions)
                {
                    format(Util.UnwrapException(ex), refSafetyAnalysis, childTags);
                }
            }

            if (compactCollection != null)
            {
                writer.WriteLine(compactCollection, ClassificationTypeNames.NumericLiteral);
            }

            void displaySubgroup(IReadOnlyCollection<PropertyLike> properties)
            {
                if (properties.Count != 0)
                {
                    var before = writer.GetResetPoint();
                    writer.WriteLine("//", ClassificationTypeNames.Comment);
                    var after = writer.Position;

                    using (var scope = writer.TryNest())
                    {
                        if (scope.Success)
                        {
                            displayProperties(properties);
                        }
                    }

                    // If no properties were displayed, remove the subgroup header too.
                    if (writer.Position == after)
                    {
                        before.Reset();
                    }
                }
            }

            void displayProperties(IEnumerable<PropertyLike> properties)
            {
                var isException = obj is Exception;
                var isSyntaxTrivia = !isException && obj is SyntaxTrivia;

                foreach (var property in properties)
                {
                    // Skip some uninteresting properties.
                    if (
                        // Only display message of exceptions.
                        (isException && property.Name is not nameof(Exception.Message)) ||
                        // Global compilation objects are too verbose and repeated.
                        property.Type.IsAssignableTo(typeof(Compilation)) ||
                        property.Type.IsAssignableTo(typeof(SyntaxTree)) ||
                        property.Type.IsAssignableTo(typeof(SemanticModel)) ||
                        // Name lists are too verbose.
                        (property.Type == typeof(ICollection<string>) && property.Name is nameof(IAssemblySymbol.TypeNames) or nameof(IAssemblySymbol.NamespaceNames)) ||
                        (property.Type == typeof(IEnumerable<string>) && property.Name is nameof(INamedTypeSymbol.MemberNames)) ||
                        // Verbose properties.
                        property.Type == typeof(ImmutableArray<Location>) ||
                        property.Type == typeof(ImmutableArray<SyntaxReference>) ||
                        property.Type == typeof(ImmutableArray<AssemblyIdentity>) ||
                        property.Type == typeof(ImmutableArray<IAssemblySymbol>) ||
                        property.Type == RoslynAccessors.AssemblySymbolArrayType ||
                        property.Name == nameof(INamespaceSymbol.ConstituentNamespaces) ||
                        // The following basically contain the parent recursively or duplicate children displayed elsewhere.
                        (isSyntaxTrivia && property.Name is nameof(SyntaxTrivia.Token)) ||
                        (property.Name is nameof(SyntaxNode.Parent) or nameof(SyntaxNode.ParentTrivia)) ||
                        (property.Name is nameof(IOperation.ChildOperations) or "Children" &&
                            type.IsAssignableTo(typeof(IOperation))) ||
                        // Preferences.
                        (options.ExcludeOperations && property.Type.IsAssignableTo(typeof(IOperation))))
                    {
                        continue;
                    }

                    var value = property.Getter(obj);

                    if (!options.DisplayPropertiesWithDefaultValue &&
                        (value is null || isDefaultValueTypeInstance(value, value.GetType()) ||
                        (isKnownCollection(value, value.GetType(), out var length, out _) && length == 0)))
                    {
                        continue;
                    }

                    using var map = writer.StartMap(value is null ? default : getSpan(value, value.GetType()));

                    writer.Write(".", ClassificationTypeNames.Punctuation);

                    if (property.IsMethod)
                    {
                        writer.Write(property.Name, ClassificationTypeNames.MethodName);
                        writer.Write("()", ClassificationTypeNames.Punctuation);
                    }
                    else
                    {
                        writer.Write(property.Name, ClassificationTypeNames.PropertyName);
                    }

                    writer.Write(" = ", ClassificationTypeNames.Punctuation);

                    if (property.Type.IsByRefLike)
                    {
                        // Cannot obtain ref structs via reflection, so just write the type.
                        writer.Write("ref struct ", ClassificationTypeNames.Keyword);
                        writer.WriteLine(property.Type.Name, ClassificationTypeNames.StructName);
                        continue;
                    }

                    // Display RawKind as <number> "<kind text>".
                    if (property.Name == nameof(SyntaxNode.RawKind) &&
                        property.Type == typeof(int) &&
                        (kindText ??= getKindText(obj, type)) != null)
                    {
                        writer.Write(formatPrimitive(value), ClassificationTypeNames.NumericLiteral);
                        writer.Write(" ", ClassificationTypeNames.WhiteSpace);
                        writer.Write(formatPrimitive(kindText), ClassificationTypeNames.StringLiteral);
                        writer.WriteLine();
                        continue;
                    }

                    format(value, refSafetyAnalysis, childTags, shouldMap: false /* we are already mapping the whole property */);
                }
            }
        }

        static bool isDefaultValueTypeInstance(object obj, Type type)
        {
            return type.IsValueType && obj.Equals(RuntimeHelpers.GetUninitializedObject(type));
        }

        static TextSpan getSpan(object obj, Type type)
        {
            if (obj is TextSpan span)
            {
                return span;
            }

            if (obj is SyntaxNode node)
            {
                return node.Span;
            }

            if (obj is SyntaxToken token)
            {
                return token.Span;
            }

            if (obj is SyntaxTrivia trivia)
            {
                return trivia.Span;
            }

            if (obj is SyntaxTokenList tokenList)
            {
                return tokenList.Span;
            }

            if (obj is SyntaxTriviaList triviaList)
            {
                return triviaList.Span;
            }

            if (obj is IOperation operation)
            {
                return operation.Syntax.Span;
            }

            if (type.IsGenericType && type.IsValueType && type.GetGenericTypeDefinition() == typeof(SyntaxList<>))
            {
                return (TextSpan)type.GetProperty(nameof(SyntaxList<>.Span))!.GetValue(obj)!;
            }

            if (RoslynAccessors.TryGetBoundNodeSyntax(obj, out var syntax))
            {
                return syntax.Span;
            }

            if (RoslynAccessors.TryGetInternalSymbolSyntax(obj, out syntax))
            {
                return syntax.Span;
            }

            if (obj is ISymbol { DeclaringSyntaxReferences: [{ } syntaxRef, ..] })
            {
                return syntaxRef.GetSyntax().Span;
            }

            return default;
        }

        static bool isKnownCollection(object obj, Type type, out int length, out Func<string, bool> propertyFilter)
        {
            if (type.IsGenericType)
            {
                var definition = type.GetGenericTypeDefinition();

                if (definition == typeof(ImmutableArray<>))
                {
                    // Note: `default` was handled previously, so this shouldn't crash.
                    length = (int)type.GetProperty(nameof(ImmutableArray<>.Length))!.GetValue(obj)!;
                    propertyFilter = static _ => false;
                    return true;
                }

                if (definition == typeof(SyntaxList<>))
                {
                    length = (int)type.GetProperty(nameof(SyntaxList<>.Count))!.GetValue(obj)!;
                    propertyFilter = static name => name != nameof(SyntaxList<>.Count);
                    return true;
                }
            }
            else // non-generic type
            {
                if (obj is SyntaxTokenList tokenList)
                {
                    length = tokenList.Count;
                    propertyFilter = length == 0
                        ? static _ => false
                        : static name => name != nameof(SyntaxTokenList.Count);
                    return true;
                }

                if (obj is SyntaxTriviaList triviaList)
                {
                    length = triviaList.Count;
                    propertyFilter = length == 0
                        ? static _ => false
                        : static name => name != nameof(SyntaxTriviaList.Count);
                    return true;
                }
            }

            length = 0;
            propertyFilter = static _ => true;
            return false;
        }

        static bool asCollection(object obj, Type type, out IEnumerable? enumerable, out string? compact)
        {
            if (type.IsGenericType && type.IsValueType)
            {
                var definition = type.GetGenericTypeDefinition();
                if (definition == typeof(SeparatedSyntaxList<>))
                {
                    enumerable = (IEnumerable)type.GetMethod(nameof(SeparatedSyntaxList<>.GetWithSeparators))!
                        .Invoke(obj, [])!;
                    compact = null;
                    return true;
                }

                if (obj is ImmutableArray<byte> { IsDefaultOrEmpty: false } byteImmutableArray)
                {
                    enumerable = null;
                    compact = "0x" + Convert.ToHexStringLower(ImmutableCollectionsMarshal.AsArray(byteImmutableArray)!);
                    return true;
                }
            }

            enumerable = obj as IEnumerable;
            compact = null;
            return enumerable != null;
        }

        static string? formatPrimitive(object? value)
        {
            return SymbolDisplay.FormatPrimitive(value!, quoteStrings: true, useHexadecimalNumbers: false);
        }

        string? getKindText(object obj, Type type)
        {
            if (getKindTextCore(obj, type) is { } kindText)
            {
                return kindText;
            }

            if ((type == typeof(SyntaxToken)
                ? getProperty(type, "Node")
                : type == typeof(SyntaxTrivia)
                ? getProperty(type, "UnderlyingNode")
                : null) is { } nodeProperty &&
                Util.GetValueOrException(options, (obj, property: nodeProperty), static (arg) => arg.property.GetValue(arg.obj)) is { } node)
            {
                return getKindTextCore(node, node.GetType());
            }

            return null;

            string? getKindTextCore(object obj, Type type)
            {
                if (getProperty(type, "KindText") is { } kindTextProperty &&
                    kindTextProperty.PropertyType == typeof(string) &&
                    Util.GetValueOrException(options, (obj, property: kindTextProperty), static (arg) => arg.property.GetValue(arg.obj)) is string { Length: > 0 } kindText)
                {
                    return kindText;
                }

                return null;
            }
        }

        static PropertyInfo? getProperty(Type type, string name)
        {
            return type.GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        }

        static bool hasMoreInterestingProperties(object obj)
        {
            return obj is SyntaxNode or SyntaxToken or SyntaxTrivia or IOperation or ISymbol;
        }

        static bool isMoreInterestingProperty(Type parentType, in PropertyLike property)
        {
            if (property.Name is nameof(SyntaxToken.Text)
                or nameof(RoslynAccessors.GetBoundRoot)
                or nameof(Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetInterceptableLocation))
            {
                return true;
            }

            var type = property.Type;

            if (type.IsValueType)
            {
                if (type.IsGenericType)
                {
                    var definition = type.GetGenericTypeDefinition();

                    return definition == typeof(SyntaxList<>) ||
                        definition == typeof(SeparatedSyntaxList<>) ||
                        (definition == typeof(ImmutableArray<>) &&
                            type.GetGenericArguments() is [{ } arg] &&
                            (arg.IsAssignableTo(typeof(IOperation)) ||
                            arg.IsAssignableTo(typeof(ISymbol))));
                }

                return type == typeof(SyntaxTrivia) ||
                    type == typeof(SyntaxTriviaList) ||
                    type == typeof(SyntaxTokenList) ||
                    type == typeof(SyntaxToken) ||
                    type == typeof(SymbolInfo);
            }

            return type.IsAssignableTo(typeof(IOperation)) ||
                type.IsAssignableTo(typeof(SyntaxNode)) ||
                type.IsAssignableTo(typeof(ISymbol)) ||
                type.IsAssignableTo(RoslynAccessors.InternalSymbolType);
        }
    }

    [NonCopyable]
    private struct Writer()
    {
        private const int maxDepth = 100;
        private const int maxLength = 100_000_000;
        private const int indentSize = 2;

        private readonly StringBuilder sb = new();
        private readonly ImmutableArray<ClassifiedSpan>.Builder classifiedSpans = ImmutableArray.CreateBuilder<ClassifiedSpan>();
        private readonly List<(StringSpan, StringSpan)> sourceToTree = [];
        private readonly List<(StringSpan, StringSpan)> treeToSource = [];
        private readonly List<(StringSpan, StringSpan)> treeToTree = [];
        private int? needsIndent;
        private int depth;

        public readonly int Position => sb.Length;

        private readonly int GetPositionAfterIndent()
        {
            return Position + ((needsIndent * indentSize) ?? 0);
        }

        [UnscopedRef] public ResetPoint GetResetPoint() => new(ref this);

        [UnscopedRef]
        public Scope TryNest()
        {
            var nested = depth + 1;
            if (nested > maxDepth)
            {
                var scope = new Scope(ref this) { Success = false };
                Write("..error", ClassificationTypeNames.Keyword);
                Write(" = ", ClassificationTypeNames.Punctuation);
                Write($"maximum depth ({maxDepth}) reached", ClassificationTypeNames.StringLiteral);
                WriteLine();
                return scope;
            }

            if (Position > maxLength)
            {
                var scope = new Scope(ref this) { Success = false };
                Write("..error", ClassificationTypeNames.Keyword);
                Write(" = ", ClassificationTypeNames.Punctuation);
                Write($"maximum length ({maxLength:N0}) reached", ClassificationTypeNames.StringLiteral);
                WriteLine();
                return scope;
            }

            return new Scope(ref this) { Success = true };
        }

        [UnscopedRef]
        public SpanScope StartMap(TextSpan sourceSpan)
        {
            return new SpanScope(ref this, sourceSpan);
        }

        [UnscopedRef]
        public Measurement StartMeasurement()
        {
            return new Measurement(ref this);
        }

        private void SetDepth(int value)
        {
            Debug.Assert(value >= 0);
            Debug.Assert(needsIndent is null || needsIndent == depth);

            depth = value;
            if (needsIndent != null)
            {
                needsIndent = value;
            }
        }

        public void Write(string? value, string classification)
        {
            Write(value, classification, static (sb, value) => sb.Append(value));
        }

        public void Write(int value, string classification)
        {
            Write(value, classification, static (sb, value) => sb.Append(value));
        }

        private void Write<T>(T value, string classification, Action<StringBuilder, T> writer)
        {
            if (needsIndent is { } indent)
            {
                sb.Append(value: ' ', repeatCount: indent * indentSize);
                needsIndent = null;
            }

            int start = sb.Length;

            writer(sb, value);

            int end = sb.Length;
            int length = end - start;
            Debug.Assert(length >= 0);

            if (length > 0)
            {
                classifiedSpans.Add(new ClassifiedSpan(
                    new TextSpan(start, length),
                    classification));
            }
        }

        public void WriteLine(string? value, string classification)
        {
            Write(value, classification);
            WriteLine();
        }

        public void WriteLine()
        {
            sb.AppendLine();
            needsIndent = depth;
        }

        private readonly void Map(TextSpan source, TextSpan tree)
        {
            sourceToTree.Add((source.ToStringSpan(), tree.ToStringSpan()));
            treeToSource.Add((tree.ToStringSpan(), source.ToStringSpan()));
        }

        public readonly void GoToDefinition(TextSpan link, TextSpan definition)
        {
            treeToTree.Add((link.ToStringSpan(), definition.ToStringSpan()));
        }

        public Result Build()
        {
            var text = sb.ToString();
            var sourceText = SourceText.From(text);
            var semanticTokenBytes = MonacoConversions.ConvertToLspFormat(sourceText, classifiedSpans); ;
            var compressed = GZipStream.Compress(semanticTokenBytes);
            var semanticTokens = Convert.ToBase64String(compressed);
            return new()
            {
                Text = text,
                SemanticTokens = semanticTokens,
                SourceToTree = new DocumentMapping(sourceToTree).Serialize(),
                TreeToSource = new DocumentMapping(treeToSource).Serialize(),
                TreeToTree = new DocumentMapping(treeToTree).Serialize(),
            };
        }

        [NonCopyable]
        public readonly ref struct ResetPoint
        {
            private readonly ref Writer writer;
            private readonly int sbLength,
                classifiedSpansLength,
                sourceToTreeLength,
                treeToSourceLength,
                treeToTreeLength,
                depth;
            private readonly int? needsIndent;

            public ResetPoint(ref Writer writer)
            {
                this.writer = ref writer;
                sbLength = writer.sb.Length;
                classifiedSpansLength = writer.classifiedSpans.Count;
                sourceToTreeLength = writer.sourceToTree.Count;
                treeToSourceLength = writer.treeToSource.Count;
                treeToTreeLength = writer.treeToTree.Count;
                depth = writer.depth;
                needsIndent = writer.needsIndent;
            }

            public void Reset()
            {
                writer.sb.Length = sbLength;
                writer.classifiedSpans.Count = classifiedSpansLength;
                writer.sourceToTree.RemoveRange(sourceToTreeLength, writer.sourceToTree.Count - sourceToTreeLength);
                writer.treeToSource.RemoveRange(treeToSourceLength, writer.treeToSource.Count - treeToSourceLength);
                writer.treeToTree.RemoveRange(treeToTreeLength, writer.treeToTree.Count - treeToTreeLength);
                writer.depth = depth;
                writer.needsIndent = needsIndent;
            }
        }

        [NonCopyable]
        public ref struct Scope
        {
            private ref Writer writer;
            private readonly int originalDepth;

            public required bool Success { get; init; }

            public Scope(ref Writer writer)
            {
                this.writer = ref writer;
                originalDepth = writer.depth;
                writer.SetDepth(originalDepth + 1);
            }

            public void Dispose()
            {
                Debug.Assert(writer.depth == originalDepth + 1);
                writer.SetDepth(originalDepth);
            }
        }

        [NonCopyable]
        public readonly ref struct SpanScope
        {
            private readonly ref Writer writer;
            private readonly TextSpan sourceSpan;
            private readonly int treeStartPosition;

            public SpanScope(ref Writer writer, TextSpan sourceSpan)
            {
                this.writer = ref writer;
                this.sourceSpan = sourceSpan;
                treeStartPosition = writer.Position;
            }

            public void Dispose()
            {
                if (sourceSpan.IsEmpty)
                {
                    return;
                }

                var treeSpan = TextSpan.FromBounds(treeStartPosition, writer.Position);
                if (!treeSpan.IsEmpty)
                {
                    writer.Map(sourceSpan, treeSpan);
                }
            }
        }

        [NonCopyable]
        public ref struct Measurement
        {
            private readonly ref Writer writer;
            private readonly int treeStartPosition;
            private int? treeStopPosition;

            public Measurement(ref Writer writer)
            {
                this.writer = ref writer;
                treeStartPosition = writer.GetPositionAfterIndent();
            }

            public void Stop()
            {
                treeStopPosition = writer.Position;
            }

            public readonly TextSpan GetSpan()
            {
                return TextSpan.FromBounds(treeStartPosition, treeStopPosition ?? writer.Position);
            }
        }
    }

    private readonly struct PropertyLike
    {
        public required string Name { get; init; }
        public required Type Type { get; init; }
        public required bool IsMethod { get; init; }
        public required Func<object, object?> Getter { get; init; }

        public static PropertyLike Create(Options options, FieldInfo field) => new()
        {
            Name = field.Name,
            Type = field.FieldType,
            IsMethod = false,
            Getter = (obj) => Util.GetValueOrException(options, (obj, field), static (arg) => arg.field.GetValue(arg.obj)),
        };

        public static PropertyLike Create(Options options, PropertyInfo property) => new()
        {
            Name = property.Name,
            Type = property.PropertyType,
            IsMethod = false,
            Getter = (obj) => Util.GetValueOrException(options, (obj, property), static (arg) => arg.property.GetValue(arg.obj)),
        };

        public static IEnumerable<PropertyLike> CreateIfNotNull(Options options, PropertyInfo? property)
        {
            return property is null ? [] : [Create(options, property)];
        }

        public static PropertyLike Create(Options options, MethodInfo simpleMethod) => new()
        {
            Name = simpleMethod.Name,
            Type = simpleMethod.ReturnType,
            IsMethod = true,
            Getter = (obj) => Util.GetValueOrException(options, (obj, simpleMethod), static (arg) => arg.simpleMethod.Invoke(arg.obj, null)),
        };

        public static IEnumerable<PropertyLike> Create<TIn, TOut>(Options options, TIn? input, string name, Func<TIn, TOut> getter, Type? type = null)
        {
            if (input is not null)
            {
                return
                [
                    new PropertyLike
                    {
                        Name = name,
                        Type = type ?? typeof(TOut),
                        IsMethod = true,
                        Getter = _ => Util.GetValueOrException(options, input, getter),
                    },
                ];
            }

            return [];
        }

        public static IEnumerable<PropertyLike> Create<TIn>(Options options, TIn? input, string name, Func<TIn, ISymbol?> getter)
        {
            if (options.ShowSymbols == SymbolDisplayKinds.Internal)
            {
                return Create(options, input, name, getUnderlying, RoslynAccessors.InternalSymbolType);
            }

            if (options.ShowSymbols == SymbolDisplayKinds.None)
            {
                return [];
            }

            Debug.Assert(options.ShowSymbols is SymbolDisplayKinds.Both or SymbolDisplayKinds.Public);
            return Create<TIn, ISymbol?>(options, input, name, getter);

            object? getUnderlying(TIn input)
            {
                var symbol = getter(input);
                return symbol != null && RoslynAccessors.TryGetUnderlyingSymbol(symbol, out var underlyingSymbol)
                    ? underlyingSymbol
                    : null;
            }
        }

        public static IEnumerable<PropertyLike> Create<TIn>(Options options, TIn? input, string name, Func<TIn, SymbolInfo> getter)
        {
            if (options.ShowSymbols == SymbolDisplayKinds.Internal)
            {
                return Create(options, input, name, getUnderlying, RoslynAccessors.InternalSymbolType);
            }

            if (options.ShowSymbols == SymbolDisplayKinds.None)
            {
                return [];
            }

            Debug.Assert(options.ShowSymbols is SymbolDisplayKinds.Both or SymbolDisplayKinds.Public);
            return Create<TIn, SymbolInfo>(options, input, name, getter);

            object? getUnderlying(TIn input)
            {
                var symbolInfo = getter(input);
                var symbol = symbolInfo.Symbol;
                return symbol != null && RoslynAccessors.TryGetUnderlyingSymbol(symbol, out var underlyingSymbol)
                    ? underlyingSymbol
                    : null;
            }
        }
    }

    private static class Util
    {
        public static object? GetValueOrException<TArg, TResult>(Options options, TArg arg, Func<TArg, TResult> selector)
        {
            try
            {
                return selector(arg);
            }
            catch (Exception ex) when (!options.ThrowExceptions)
            {
                return UnwrapException(ex);
            }
        }

        public static Exception UnwrapException(Exception ex) => ex switch
        {
            TargetInvocationException { InnerException: { } inner } => inner,
            _ => ex,
        };
    }

    private sealed class ObjectEqualityComparer : IEqualityComparer<object>
    {
        private static readonly SymbolEqualityComparer symbolComparer = SymbolEqualityComparer.Default;
        private static readonly ReferenceEqualityComparer objectComparer = ReferenceEqualityComparer.Instance;

        public static ObjectEqualityComparer Instance { get; } = new();

        private ObjectEqualityComparer() { }

        public new bool Equals(object? x, object? y)
        {
            if (x is ISymbol xSymbol && y is ISymbol ySymbol)
            {
                return symbolComparer.Equals(xSymbol, ySymbol);
            }

            if (RoslynAccessors.TryGetInternalSymbolEquality(x, y, out bool internalSymbolsEqual))
            {
                return internalSymbolsEqual;
            }

            return objectComparer.Equals(x, y);
        }

        public int GetHashCode(object obj)
        {
            if (obj is ISymbol symbol)
            {
                return symbolComparer.GetHashCode(symbol);
            }

            if (RoslynAccessors.TryGetInternalSymbolHashCode(obj, out int internalSymbolHashCode))
            {
                return internalSymbolHashCode;
            }

            return objectComparer.GetHashCode(obj);
        }
    }

    public readonly struct Result
    {
        public required string Text { get; init; }
        public required string SemanticTokens { get; init; }
        public required string SourceToTree { get; init; }
        public required string TreeToSource { get; init; }
        public required string TreeToTree { get; init; }
    }
}
