namespace DotNetLab;

public sealed record class AssemblyRecipe
{
    [AllowNull] // it's guaranteed to be initialized through Data.init setter
    private volatile AssemblyData data;

    /// <summary>
    /// File name without the extension.
    /// </summary>
    public required string Name { get; init; }

    public required string FileName { get; init; }

    public required AssemblyData Data
    {
        get => data;
        init => data = value;
    }

    public ByteArraySource? Documentation { get; init; }

    /// <summary>
    /// Where does this assembly come from.
    /// </summary>
    public required string Source { get; init; }

    /// <summary>
    /// Whether to load the assembly when executing the code.
    /// Otherwise it is only used during compilation.
    /// </summary>
    public required bool LoadForExecution { get; init; }

    public void EnsureDllFormat(IWebcilUtil webcilUtil)
    {
        switch (Data.Format)
        {
            case AssemblyDataFormat.Dll:
                break;

            case AssemblyDataFormat.Webcil:
                {
                    var stream = Data.Bytes.OpenRead(out var shouldDispose);
                    using var _ = shouldDispose ? stream : null;
                    var dllBytes = webcilUtil.WebcilToDll(stream);
                    data = new(dllBytes, AssemblyDataFormat.Dll);
                }
                break;

            default:
                throw new NotSupportedException($"Unsupported assembly format: {Data.Format}");
        }
    }
}

public sealed class AssemblyData(ByteArraySourceUnion bytes, AssemblyDataFormat format)
{
    public ByteArraySource Bytes { get; } = new(bytes);

    public AssemblyDataFormat Format { get; } = format;
}

public enum AssemblyDataFormat
{
    Dll,
    Webcil,
}
