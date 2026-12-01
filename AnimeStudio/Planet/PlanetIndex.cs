using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;

namespace AnimeStudio;

internal sealed class PlanetIndex(byte[] data)
{
    internal static void WriteCsv(Stream source, long length, TextWriter output)
    {
        if (length < 8 || length > Array.MaxLength)
        {
            throw new InvalidDataException("Invalid Planet index length.");
        }
        var data = new byte[(int)length];
        source.ReadExactly(data);
        new PlanetIndex(data).WriteRecords(output);
    }

    private void WriteRecords(TextWriter output)
    {
        int root = Count(ReadUInt32(0));
        int rootTable = ReadTable(root, 3);
        int vectorField = ReadField(root, rootTable, 2, sizeof(uint));
        var (entries, count) = ReadVector(vectorField);

        output.WriteLine("record_id,name_hash,block_id,block_offset,dependency_record_ids");
        ulong previousHash = 0;
        for (int i = 0; i < count; i++)
        {
            int record = FollowOffset(entries + i * 4);
            int table = ReadTable(record, 4);
            int hashField = ReadField(record, table, 0, sizeof(ulong));
            if (hashField == 0)
            {
                throw new InvalidDataException("Planet index record is missing its name hash.");
            }
            ulong hash = BinaryPrimitives.ReadUInt64BigEndian(Slice(hashField, 8)) ^ 0x9E8516000016859EUL;
            if (i > 0 && hash <= previousHash)
            {
                throw new InvalidDataException("Planet index hashes are not sorted.");
            }
            previousHash = hash;
            int blockField = ReadField(record, table, 1, sizeof(uint));
            int offsetField = ReadField(record, table, 2, sizeof(uint));
            uint block = blockField == 0 ? 0 : ReadUInt32(blockField);
            uint offset = offsetField == 0 ? 0 : ReadUInt32(offsetField);
            output.Write(FormattableString.Invariant($"{i},{hash:x16},{block},{offset},"));

            int depField = ReadField(record, table, 3, sizeof(uint));
            if (depField != 0)
            {
                var (dependencies, depCount) = ReadVector(depField);
                for (int dep = 0; dep < depCount; dep++)
                {
                    uint dependency = ReadUInt32(dependencies + dep * 4);
                    if (dependency >= count)
                    {
                        throw new InvalidDataException("Planet index dependency is outside the record vector.");
                    }
                    if (dep > 0)
                    {
                        output.Write('|');
                    }
                    output.Write(dependency.ToString(CultureInfo.InvariantCulture));
                }
            }
            output.WriteLine();
        }
    }

    private int ReadTable(int record, int fieldCount)
    {
        long address = (long)record - unchecked((int)ReadUInt32(record));
        if (address < 0 || address > data.Length - 4)
        {
            throw new InvalidDataException("Planet index vtable pointer is outside the file.");
        }
        int table = (int)address;
        int bytes = ReadUInt16(table);
        int objectSize = ReadUInt16(table + 2);
        if (bytes < 4 + fieldCount * 2 || (bytes & 1) != 0 || objectSize < 4)
        {
            throw new InvalidDataException("Invalid Planet index vtable layout.");
        }
        Slice(table, bytes);
        Slice(record, objectSize);
        return table;
    }

    private int ReadField(int record, int table, int field, int size)
    {
        int offset = ReadUInt16(table + 4 + field * 2);
        if (offset == 0)
        {
            return 0;
        }
        if (offset < 4 || offset + size > ReadUInt16(table + 2))
        {
            throw new InvalidDataException("Planet index field is outside its record.");
        }
        return record + offset;
    }

    private (int Start, int Count) ReadVector(int field)
    {
        int vector = FollowOffset(field);
        int count = Count(ReadUInt32(vector));
        int start = vector + 4;
        if (count > (data.Length - start) / 4)
        {
            throw new InvalidDataException("Planet index vector is outside the file.");
        }
        return (start, count);
    }

    private int FollowOffset(int field)
    {
        uint relative = ReadUInt32(field);
        if (field == 0 || relative < 4 || relative > data.Length - 4 - field)
        {
            throw new InvalidDataException("Planet index offset is outside the file.");
        }
        return field + (int)relative;
    }

    private static int Count(uint value) => value <= int.MaxValue ? (int)value : throw new InvalidDataException("Planet index count is out of range.");

    private ushort ReadUInt16(int address) => (ushort)(BinaryPrimitives.ReadUInt16BigEndian(Slice(address, 2)) ^ 0x9494);

    private uint ReadUInt32(int address) => BinaryPrimitives.ReadUInt32BigEndian(Slice(address, 4)) ^ 0x92858592U;

    private ReadOnlySpan<byte> Slice(int address, int size)
    {
        if (address < 0 || address > data.Length - size)
        {
            throw new InvalidDataException("Planet index read is outside the file.");
        }
        return data.AsSpan(address, size);
    }
}
