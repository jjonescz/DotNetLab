using Microsoft.NET.WebAssembly.Webcil;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DotNetLab;

public sealed class WebcilUtil : IWebcilUtil
{
    public static WebcilUtil Instance { get; } = new();

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ConvertFromWebcil")]
    private static extern byte[] ConvertFromWebcil(
        [UnsafeAccessorType("MetadataReferenceService.BlazorWasm.WasmWebcil.WebcilConverterUtil, MetadataReferenceService.BlazorWasm")]
        object? target,
        Stream stream,
        bool wrappedInWebAssembly);

    private WebcilUtil() { }

    public ImmutableArray<byte> WebcilToDll(Stream stream)
    {
        return ImmutableCollectionsMarshal.AsImmutableArray(ConvertFromWebcil(null, stream, wrappedInWebAssembly: true));
    }

    public Stream DllToWebcil(FileStream inputStream)
    {
        var converter = WebcilConverter.FromPortableExecutable("", "");

        using var reader = new PEReader(inputStream);
        converter.GatherInfo(reader, out var wcInfo, out var peInfo);

        var tempStream = new MemoryStream();
        converter.WriteConversionTo(tempStream, inputStream, peInfo, wcInfo);
        tempStream.Seek(0, SeekOrigin.Begin);

        var wrapper = new WebcilWasmWrapper(tempStream);
        var outputStream = new MemoryStream();
        wrapper.WriteWasmWrappedWebcil(outputStream);
        outputStream.Seek(0, SeekOrigin.Begin);

        return outputStream;
    }
}
