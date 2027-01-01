namespace DotNetLab;

public interface IWebcilUtil
{
    ImmutableArray<byte> WebcilToDll(Stream stream);
    Stream DllToWebcil(FileStream inputStream);
}

public sealed class UnsupportedWebcilUtil : IWebcilUtil
{
    public static UnsupportedWebcilUtil Instance { get; } = new();

    private UnsupportedWebcilUtil() { }

    public ImmutableArray<byte> WebcilToDll(Stream stream)
    {
        throw new NotSupportedException("Webcil to DLL conversion is not supported on this platform.");
    }

    public Stream DllToWebcil(FileStream inputStream)
    {
        throw new NotSupportedException("DLL to Webcil conversion is not supported on this platform.");
    }
}
