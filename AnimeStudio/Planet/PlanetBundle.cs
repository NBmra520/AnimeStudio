using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;

namespace AnimeStudio;

internal static class PlanetBundle
{
    internal const string UnityRevision = "2022.3.43f1";
    private const int SeedOffset = 7;
    private const int EncryptedHeaderOffset = SeedOffset + 12;
    private const int EncryptedHeaderSize = 32;
    private const int BlockEntrySize = 10;
    private const ushort EncryptedLz4 = 5;

    private static ReadOnlySpan<byte> UnityHeader => "UnityFS\0\0\0\0\x07"u8;
    private static readonly byte[] VersionStrings = System.Text.Encoding.ASCII.GetBytes($"5.x.x\0{UnityRevision}\0");

    private readonly record struct Block(int Size, int CompressedSize, ushort Flag);

    internal static void WriteUnityFs(Stream input, Stream output)
    {
        long start = input.Position;
        Span<byte> header = stackalloc byte[EncryptedHeaderOffset + EncryptedHeaderSize];
        input.ReadExactly(header);
        if (!header[..SeedOffset].SequenceEqual(HygUtils.Signature))
        {
            throw new InvalidDataException($"Missing Planet HYG signature at offset 0x{start:X}.");
        }

        uint key1 = BinaryPrimitives.ReadUInt32BigEndian(header[SeedOffset..]);
        ulong key2 = BinaryPrimitives.ReadUInt64BigEndian(header[(SeedOffset + 4)..]);
        var decodedHeader = header[EncryptedHeaderOffset..];
        HygUtils.Decrypt(decodedHeader, key1, key2, skipScrambling: false);
        long bundleSize = BinaryPrimitives.ReadInt64LittleEndian(decodedHeader);
        int tableSize = BinaryPrimitives.ReadInt32LittleEndian(decodedHeader[8..]);
        int unpackedTableSize = BinaryPrimitives.ReadInt32LittleEndian(decodedHeader[12..]);
        long tableOffset = Align16(header.Length);
        long payloadOffset = Align16(tableOffset + tableSize);
        if (tableSize < 16 || tableSize > Array.MaxLength || unpackedTableSize < 24 ||
            unpackedTableSize > Array.MaxLength || unpackedTableSize > 255L * tableSize ||
            bundleSize < payloadOffset || bundleSize > input.Length - start)
        {
            throw new InvalidDataException($"Invalid Planet bundle sizes at offset 0x{start:X}.");
        }

        input.Position = start + tableOffset;
        var table = ReadTable(input, tableSize, unpackedTableSize);
        long payloadSize = bundleSize - payloadOffset;
        var blocks = NormalizeTable(table, payloadSize);
        input.Position = start + payloadOffset;

        WriteHeader(output, table.Length, payloadSize);
        output.Write(table);
        output.AlignStream(16);
        foreach (var block in blocks)
        {
            WriteBlock(input, output, block);
        }
    }

    private static byte[] ReadTable(Stream input, int size, int unpackedSize)
    {
        var compressed = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            var source = compressed.AsSpan(0, size);
            input.ReadExactly(source);
            HygUtils.Decrypt(source, (ulong)size, (ulong)unpackedSize);
            var table = new byte[unpackedSize];
            Decompress(source, table);
            return table;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(compressed);
        }
    }

    private static Block[] NormalizeTable(Span<byte> table, long payloadSize)
    {
        const int blockListOffset = 20;
        int blockCount = BinaryPrimitives.ReadInt32BigEndian(table[16..]);
        if (blockCount < 0 || blockCount > (table.Length - blockListOffset - 4) / BlockEntrySize)
        {
            throw new InvalidDataException("Invalid Planet block count.");
        }

        var blocks = new Block[blockCount];
        long unpackedSize = 0;
        int position = blockListOffset;
        for (int i = 0; i < blocks.Length; i++, position += BlockEntrySize)
        {
            var entry = table.Slice(position, BlockEntrySize);
            int size = BinaryPrimitives.ReadInt32BigEndian(entry);
            int compressedSize = BinaryPrimitives.ReadInt32BigEndian(entry[4..]);
            ushort flag = BinaryPrimitives.ReadUInt16BigEndian(entry[8..]);
            if (size < 0 || size > Array.MaxLength || compressedSize < 0 ||
                compressedSize > Array.MaxLength || compressedSize > payloadSize)
            {
                throw new InvalidDataException("Invalid Planet data block size.");
            }
            switch (flag)
            {
                case 0 when size == compressedSize:
                case 2 or 3 when compressedSize > 0 && size <= 255L * compressedSize:
                    break;
                case EncryptedLz4 when compressedSize >= 16 && size <= 255L * compressedSize:
                    BinaryPrimitives.WriteUInt16BigEndian(entry[8..], (ushort)CompressionType.Lz4);
                    break;
                default:
                    throw new InvalidDataException($"Invalid Planet data block flag or length (0x{flag:X}).");
            }
            blocks[i] = new Block(size, compressedSize, flag);
            unpackedSize += size;
            payloadSize -= compressedSize;
        }

        if (payloadSize != 0)
        {
            throw new InvalidDataException("Planet block sizes do not cover the declared bundle length.");
        }
        ValidateDirectory(table[position..], unpackedSize);
        return blocks;
    }

    private static void ValidateDirectory(ReadOnlySpan<byte> directory, long unpackedSize)
    {
        int count = BinaryPrimitives.ReadInt32BigEndian(directory);
        directory = directory[4..];
        const int nodeHeaderSize = 20;
        if (count < 0 || count > directory.Length / (nodeHeaderSize + 1))
        {
            throw new InvalidDataException("Invalid Planet directory node count.");
        }
        for (int i = 0; i < count; i++)
        {
            if (directory.Length < nodeHeaderSize + 1)
            {
                throw new InvalidDataException("Truncated Planet directory node.");
            }
            long offset = BinaryPrimitives.ReadInt64BigEndian(directory);
            long size = BinaryPrimitives.ReadInt64BigEndian(directory[8..]);
            int terminator = directory[nodeHeaderSize..].IndexOf((byte)0);
            if (offset < 0 || size < 0 || offset > unpackedSize || size > unpackedSize - offset || terminator <= 0)
            {
                throw new InvalidDataException("Invalid Planet directory node.");
            }
            directory = directory[(nodeHeaderSize + terminator + 1)..];
        }
        if (!directory.IsEmpty)
        {
            throw new InvalidDataException("Unexpected data after the Planet directory.");
        }
    }

    private static void WriteHeader(Stream output, int tableSize, long payloadSize)
    {
        Span<byte> fields = stackalloc byte[20];
        long offset = Align16(UnityHeader.Length + VersionStrings.Length + fields.Length);
        BinaryPrimitives.WriteInt64BigEndian(fields, Align16(offset + tableSize) + payloadSize);
        BinaryPrimitives.WriteInt32BigEndian(fields[8..], tableSize);
        BinaryPrimitives.WriteInt32BigEndian(fields[12..], tableSize);
        const ArchiveFlags flags = ArchiveFlags.BlocksAndDirectoryInfoCombined | ArchiveFlags.BlockInfoNeedPaddingAtStart;
        BinaryPrimitives.WriteUInt32BigEndian(fields[16..], (uint)flags);
        output.Write(UnityHeader);
        output.Write(VersionStrings);
        output.Write(fields);
        output.AlignStream(16);
    }

    private static void WriteBlock(Stream input, Stream output, Block block)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(block.CompressedSize);
        try
        {
            var data = buffer.AsSpan(0, block.CompressedSize);
            input.ReadExactly(data);
            if (block.Flag != 0)
            {
                if (block.Flag == EncryptedLz4)
                {
                    HygUtils.Decrypt(data, (ulong)block.CompressedSize, (ulong)block.Size);
                }
                var decoded = ArrayPool<byte>.Shared.Rent(block.Size);
                try
                {
                    Decompress(data, decoded.AsSpan(0, block.Size));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(decoded);
                }
            }
            output.Write(data);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void Decompress(ReadOnlySpan<byte> source, Span<byte> target)
    {
        try
        {
            if (LZ4.Instance.Decompress(source, target) != target.Length)
            {
                throw new InvalidDataException("Planet LZ4 block does not match its declared size.");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("Invalid Planet LZ4 data.", ex);
        }
    }

    private static long Align16(long value) => (value + 15) & ~15L;
}
