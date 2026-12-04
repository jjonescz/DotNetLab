using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace DotNetLab;

/// <summary>
/// Reads assemblies from the .NET for Android assembly store
/// (<c>lib/{abi}/libassembly-store.so</c> inside the APK).
/// Release builds have no assembly files on disk (<see cref="System.Reflection.Assembly.Location"/> is empty),
/// but we need the raw bytes to load the compiler into a separate <see cref="System.Runtime.Loader.AssemblyLoadContext"/>.
/// </summary>
/// <remarks>
/// Format: <see href="https://github.com/dotnet/android/blob/3cd740eed7ec8395586f72a89d42bae2b9b55a4a/tests/Utilities/AssemblyStore/StoreReader_V2.cs"/>.
/// </remarks>
internal sealed class AndroidAssemblyStore
{
    private const uint ElfMagic = 0x464C457F; // "\x7fELF"
    private const uint StoreMagic = 0x41424158; // "XABA"
    private const uint ZstandardMagic = 0x535A4158; // "XAZS"
    private const uint Lz4Magic = 0x5A4C4158; // "XALZ"
    private const uint HeaderSize = 5 * sizeof(uint);

#if ANDROID
    private static readonly Lazy<AndroidAssemblyStore?> instance = new(Open);
#endif

    private readonly string filePath;
    private readonly long storeOffset;
    private readonly FrozenDictionary<string, (uint Offset, uint Size)> entries;

    private AndroidAssemblyStore(string filePath, long storeOffset, FrozenDictionary<string, (uint Offset, uint Size)> entries)
    {
        this.filePath = filePath;
        this.storeOffset = storeOffset;
        this.entries = entries;
    }

#if ANDROID
    public static Task<ImmutableArray<byte>> LoadAsync(string assemblyName)
    {
        return Task.Run(() => instance.Value?.TryLoad($"{assemblyName}.dll") ?? default);
    }
#endif

    internal IEnumerable<string> AssemblyFileNames => entries.Keys;

    internal ImmutableArray<byte> TryLoad(string fileName)
    {
        if (!entries.TryGetValue(fileName, out var entry))
        {
            return default;
        }

        var data = new byte[entry.Size];
        using (var stream = File.OpenRead(filePath))
        {
            stream.Position = storeOffset + entry.Offset;
            stream.ReadExactly(data);
        }

        if (data.Length >= 3 * sizeof(uint))
        {
            var magic = BinaryPrimitives.ReadUInt32LittleEndian(data);
            if (magic == ZstandardMagic)
            {
                var uncompressedLength = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(2 * sizeof(uint)));
                var result = new byte[uncompressedLength];
                if (!ZstandardDecoder.TryDecompress(data.AsSpan(3 * sizeof(uint)), result, out int written) ||
                    written != result.Length)
                {
                    throw new InvalidDataException($"Failed to decompress '{fileName}' from the assembly store.");
                }

                return ImmutableCollectionsMarshal.AsImmutableArray(result);
            }

            if (magic == Lz4Magic)
            {
                throw new NotSupportedException($"LZ4-compressed assembly '{fileName}' is not supported.");
            }
        }

        return ImmutableCollectionsMarshal.AsImmutableArray(data);
    }

#if ANDROID
    private static AndroidAssemblyStore? Open()
    {
        var abi = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64-v8a",
            Architecture.X64 => "x86_64",
            Architecture.Arm => "armeabi-v7a",
            Architecture.X86 => "x86",
            _ => null,
        };

        if (abi is null || Android.App.Application.Context.ApplicationInfo is not { } appInfo)
        {
            return null;
        }

        return Open(appInfo.NativeLibraryDir, [appInfo.SourceDir, .. appInfo.SplitSourceDirs ?? []], abi);
    }
#endif

    internal static AndroidAssemblyStore? Open(string? nativeLibraryDir, IEnumerable<string?> apks, string abi)
    {
        string[] fileNames = ["libassembly-store.so", $"libassemblies.{abi}.blob.so"];

        // Native libraries might be extracted on disk.
        if (nativeLibraryDir is not null)
        {
            foreach (var fileName in fileNames)
            {
                var path = Path.Join(nativeLibraryDir, fileName);
                if (File.Exists(path))
                {
                    return Read(path, 0);
                }
            }
        }

        // Otherwise, they are stored uncompressed in the base APK or in an ABI split APK.
        foreach (var apk in apks)
        {
            if (apk is null || !File.Exists(apk))
            {
                continue;
            }

            foreach (var fileName in fileNames)
            {
                if (TryFindStoredZipEntry(apk, $"lib/{abi}/{fileName}") is { } offset)
                {
                    return Read(apk, offset);
                }
            }
        }

        return null;
    }

    private static AndroidAssemblyStore Read(string path, long fileOffset)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);

        stream.Position = fileOffset;
        if (reader.ReadUInt32() == ElfMagic)
        {
            stream.Position = fileOffset;
            fileOffset += FindElfPayloadOffset(reader);
        }

        stream.Position = fileOffset;
        if (reader.ReadUInt32() != StoreMagic)
        {
            throw new InvalidDataException("Invalid assembly store magic.");
        }

        var version = reader.ReadUInt32();
        var formatVersion = version & 0xFFFF;
        if (formatVersion is not (2 or 3))
        {
            throw new NotSupportedException($"Unsupported assembly store version 0x{version:x}.");
        }

        var entryCount = reader.ReadUInt32();
        var indexEntryCount = reader.ReadUInt32();
        var indexSize = reader.ReadUInt32();

        stream.Position = fileOffset + HeaderSize + indexSize;

        var descriptors = new (uint Offset, uint Size)[entryCount];
        for (int i = 0; i < descriptors.Length; i++)
        {
            reader.ReadUInt32(); // mapping_index
            var dataOffset = reader.ReadUInt32();
            var dataSize = reader.ReadUInt32();
            reader.ReadUInt32(); // debug_data_offset
            reader.ReadUInt32(); // debug_data_size
            reader.ReadUInt32(); // config_data_offset
            reader.ReadUInt32(); // config_data_size
            descriptors[i] = (dataOffset, dataSize);
        }

        var entries = new Dictionary<string, (uint Offset, uint Size)>((int)entryCount);
        for (int i = 0; i < descriptors.Length; i++)
        {
            var nameLength = reader.ReadUInt32();
            var name = Encoding.UTF8.GetString(reader.ReadBytes((int)nameLength));
            entries.TryAdd(name, descriptors[i]);
        }

        return new AndroidAssemblyStore(path, fileOffset, entries.ToFrozenDictionary());
    }

    /// <summary>
    /// Finds the offset of the <c>payload</c> section in an ELF shared library (relative to the start of the ELF image).
    /// </summary>
    private static long FindElfPayloadOffset(BinaryReader reader)
    {
        var stream = reader.BaseStream;
        var start = stream.Position;

        stream.Position = start + 4;
        var is64 = reader.ReadByte() == 2; // EI_CLASS

        long sectionHeadersOffset;
        ushort sectionHeaderSize, sectionCount, sectionNamesIndex;
        if (is64)
        {
            stream.Position = start + 0x28;
            sectionHeadersOffset = (long)reader.ReadUInt64();
            stream.Position = start + 0x3A;
        }
        else
        {
            stream.Position = start + 0x20;
            sectionHeadersOffset = reader.ReadUInt32();
            stream.Position = start + 0x2E;
        }

        sectionHeaderSize = reader.ReadUInt16();
        sectionCount = reader.ReadUInt16();
        sectionNamesIndex = reader.ReadUInt16();

        (uint NameOffset, long Offset) readSection(int index)
        {
            stream.Position = start + sectionHeadersOffset + (long)index * sectionHeaderSize;
            var nameOffset = reader.ReadUInt32();
            if (is64)
            {
                stream.Position += 4 + 8 + 8; // sh_type, sh_flags, sh_addr
                return (nameOffset, (long)reader.ReadUInt64());
            }

            stream.Position += 4 + 4 + 4; // sh_type, sh_flags, sh_addr
            return (nameOffset, reader.ReadUInt32());
        }

        var namesOffset = readSection(sectionNamesIndex).Offset;
        var expectedName = "payload\0"u8;
        Span<byte> nameBuffer = stackalloc byte[expectedName.Length];
        for (int i = 0; i < sectionCount; i++)
        {
            var section = readSection(i);
            stream.Position = start + namesOffset + section.NameOffset;
            stream.ReadExactly(nameBuffer);
            if (nameBuffer.SequenceEqual(expectedName))
            {
                return section.Offset;
            }
        }

        throw new InvalidDataException("Assembly store ELF does not contain the 'payload' section.");
    }

    /// <summary>
    /// Finds the absolute file offset of the data of an uncompressed (stored) ZIP entry.
    /// </summary>
    private static long? TryFindStoredZipEntry(string zipPath, string entryName)
    {
        using var stream = File.OpenRead(zipPath);
        using var reader = new BinaryReader(stream);

        // Find the end of central directory record (it can be followed by a comment of up to 64 KiB).
        const uint eocdSignature = 0x06054B50;
        var tailLength = (int)Math.Min(stream.Length, 22 + ushort.MaxValue);
        var tail = new byte[tailLength];
        stream.Position = stream.Length - tailLength;
        stream.ReadExactly(tail);
        int eocd = -1;
        for (int i = tail.Length - 22; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) == eocdSignature)
            {
                eocd = i;
                break;
            }
        }

        if (eocd < 0)
        {
            return null;
        }

        var entryCount = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocd + 10));
        var centralDirectoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd + 16));

        var expectedName = Encoding.UTF8.GetBytes(entryName);
        stream.Position = centralDirectoryOffset;
        for (int i = 0; i < entryCount; i++)
        {
            if (reader.ReadUInt32() != 0x02014B50)
            {
                return null;
            }

            stream.Position += 6; // version made by, version needed, flags
            var compressionMethod = reader.ReadUInt16();
            stream.Position += 16; // time, date, crc, compressed size, uncompressed size
            var nameLength = reader.ReadUInt16();
            var extraLength = reader.ReadUInt16();
            var commentLength = reader.ReadUInt16();
            stream.Position += 8; // disk number, internal attributes, external attributes
            var localHeaderOffset = reader.ReadUInt32();
            var name = reader.ReadBytes(nameLength);
            stream.Position += extraLength + commentLength;

            if (!name.AsSpan().SequenceEqual(expectedName))
            {
                continue;
            }

            if (compressionMethod != 0)
            {
                return null;
            }

            stream.Position = localHeaderOffset + 26;
            var localNameLength = reader.ReadUInt16();
            var localExtraLength = reader.ReadUInt16();
            return localHeaderOffset + 30L + localNameLength + localExtraLength;
        }

        return null;
    }
}
