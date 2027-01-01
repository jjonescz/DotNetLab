using System.Runtime.InteropServices;

namespace DotNetLab;

public readonly union ByteArraySourceUnion(
    byte[], // immutable, but stored as a normal array to avoid boxing
    string,
    EmbeddedResource,
    Stream,
    Func<Task<ImmutableArray<byte>>>)
{
    public static implicit operator ByteArraySourceUnion(ImmutableArray<byte> bytes) => ImmutableCollectionsMarshal.AsArray(bytes)!;
}

public sealed class ByteArraySource(ByteArraySourceUnion value)
{
    private readonly ByteArraySourceUnion initialValue = value;
    private volatile byte[]? cachedBytes;

    public ByteArraySourceUnion Value
    {
        get
        {
            if (cachedBytes != null)
            {
                return cachedBytes;
            }

            return initialValue;
        }
    }

    public ImmutableArray<byte> LoadBytes()
    {
        byte[]? loaded;

        switch (Value)
        {
            case byte[] bytes:
                return ImmutableCollectionsMarshal.AsImmutableArray(bytes);

            case string path:
                loaded = File.ReadAllBytes(path);
                break;

            case EmbeddedResource resource:
                loaded = ImmutableCollectionsMarshal.AsArray(resource.ReadBytes())!;
                break;

            case MemoryStream stream:
                {
                    var bytes = stream.TryGetBuffer(out var buffer) ? buffer : stream.ToArray();

                    if (bytes.Array is null)
                    {
                        loaded = null;
                        break;
                    }

                    if (bytes.Offset == 0 && bytes.Count == bytes.Array.Length)
                    {
                        loaded = bytes.Array;
                        break;
                    }

                    loaded = bytes.ToArray();
                    break;
                }

            default:
                throw new NotSupportedException($"Unsupported data source {Value.GetType().FullName}.");
        }

        cachedBytes = loaded;

        return ImmutableCollectionsMarshal.AsImmutableArray(loaded);
    }

    public Stream OpenRead(out bool shouldDispose)
    {
        switch (Value)
        {
            case byte[] bytes:
                shouldDispose = true;
                return new MemoryStream(bytes, writable: false);

            case string path:
                shouldDispose = true;
                return File.OpenRead(path);

            case EmbeddedResource resource:
                shouldDispose = true;
                return resource.OpenRead();

            case Stream stream:
                shouldDispose = false;
                stream.Seek(0, SeekOrigin.Begin);
                return stream;

            default:
                throw new NotSupportedException($"Unsupported data source {Value.GetType().FullName}.");
        }
    }

    public Task<ImmutableArray<byte>> LoadAsync()
    {
        if (Value is Func<Task<ImmutableArray<byte>>> loader)
        {
            return loader();
        }

        throw new NotSupportedException($"Unsupported data source {Value.GetType().FullName} for async loading.");
    }

    public string? TryGetFilePath() => Value is string path ? path : null;

    public bool TryGetBytesFast(out ImmutableArray<byte> result)
    {
        switch (Value)
        {
            case byte[] bytes:
                result = ImmutableCollectionsMarshal.AsImmutableArray(bytes);
                return true;

            case MemoryStream stream:
                {
                    if (stream.TryGetBuffer(out var segment) &&
                        segment.Array is not null &&
                        segment.Offset == 0 &&
                        segment.Count == segment.Array.Length)
                    {
                        result = ImmutableCollectionsMarshal.AsImmutableArray(segment.Array);
                        return true;
                    }

                    result = default;
                    return false;
                }

            default:
                result = default;
                return false;
        }
    }

    public bool TryGetArraySegmentFast(out ArraySegment<byte> result)
    {
        switch (Value)
        {
            case byte[] bytes:
                result = bytes;
                return true;

            case MemoryStream stream:
                {
                    if (stream.TryGetBuffer(out result) &&
                        result.Array is not null)
                    {
                        return true;
                    }

                    result = default;
                    return false;
                }

            default:
                result = default;
                return false;
        }
    }

    public ArraySegment<byte> LoadArraySegment()
    {
        if (TryGetArraySegmentFast(out var result))
        {
            return result;
        }

        return ImmutableCollectionsMarshal.AsArray(LoadBytes())!;
    }

    public bool TryGetStreamFast(
        [NotNullWhen(returnValue: true)] out Stream? result,
        out bool shouldDispose,
        Then ifByteArray,
        Then ifFile)
    {
        switch (Value)
        {
            case byte[] bytes:
                switch (ifByteArray)
                {
                    case Then.Ignore:
                        result = null;
                        shouldDispose = false;
                        return false;

                    case Then.Load:
                        result = new MemoryStream(bytes, writable: false);
                        shouldDispose = true;
                        return true;

                    case Then.Assert:
                        Debug.Fail($"Unexpected byte array case of {nameof(ByteArraySource)} encountered.");
                        goto case Then.Ignore;

                    default:
                        throw new ArgumentOutOfRangeException(
                            paramName: nameof(ifByteArray),
                            actualValue: ifByteArray,
                            message: $"Unrecognized {nameof(Then)} value: {ifByteArray}");
                }

            case EmbeddedResource resource:
                result = resource.OpenRead();
                shouldDispose = true;
                return true;

            case Stream stream:
                stream.Seek(0, SeekOrigin.Begin);
                result = stream;
                shouldDispose = false;
                return true;

            case string filePath:
                switch (ifFile)
                {
                    case Then.Ignore:
                        result = null;
                        shouldDispose = false;
                        return false;

                    case Then.Load:
                        result = File.OpenRead(filePath);
                        shouldDispose = true;
                        return true;

                    case Then.Assert:
                        Debug.Fail($"Unexpected file case of {nameof(ByteArraySource)} encountered.");
                        goto case Then.Ignore;

                    default:
                        throw new ArgumentOutOfRangeException(
                            paramName: nameof(ifFile),
                            actualValue: ifFile,
                            message: $"Unrecognized {nameof(Then)} value: {ifFile}");
                }

            default:
                result = null;
                shouldDispose = false;
                return false;
        }
    }
}

public enum Then
{
    Ignore,
    Load,
    Assert,
}

public readonly record struct EmbeddedResource(string Name, Assembly Assembly)
{
    public ImmutableArray<byte> ReadBytes()
    {
        using var stream = OpenRead();
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes, 0, bytes.Length);
        return ImmutableCollectionsMarshal.AsImmutableArray(bytes);
    }

    public Stream OpenRead()
    {
        return Assembly.GetManifestResourceStream(Name)
            ?? throw new InvalidOperationException($"Did not find resource '{Name}'.");
    }
}
