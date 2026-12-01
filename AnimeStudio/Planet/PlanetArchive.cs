using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace AnimeStudio;

public static class PlanetArchive
{
    private const string IndexName = "0.blk";
    private const string ApkIndexPath = "assets/AssetBundle/" + IndexName;
    private const string ApkBlocksPath = "assets/AssetBundle/blocks/";
    private const int MemoryBufferLimit = 32 * 1024 * 1024;

    internal static bool IsApk(FileReader reader) => reader.FileType == FileType.ZipFile &&
        Path.GetExtension(reader.FileName).Equals(".apk", StringComparison.OrdinalIgnoreCase);

    private static bool IsIndex(FileReader reader) => reader.FileType == FileType.ResourceFile &&
        reader.FileName.Equals(IndexName, StringComparison.OrdinalIgnoreCase);

    public static bool CanExtract(FileReader reader) => reader.FileType == FileType.HygFile || IsApk(reader) || IsIndex(reader);

    public static int Extract(FileReader reader, string outputPath)
    {
        string root = Path.Combine(outputPath, reader.FileName + "_unpacked");
        if (IsIndex(reader))
        {
            return ExtractIndex(reader.BaseStream, reader.Length, root);
        }

        int count = 0;
        if (IsApk(reader))
        {
            using var apk = new ZipArchive(reader.BaseStream, ZipArchiveMode.Read, leaveOpen: true);
            foreach (var entry in GetArchiveBlocks(apk))
            {
                using var source = OpenArchiveBlock(entry);
                count += ExtractBlock(source, Path.Combine(root, entry.Name + "_unpacked"));
            }
            var index = apk.GetEntry(ApkIndexPath);
            if (index != null)
            {
                using var source = index.Open();
                count += ExtractIndex(source, index.Length, root);
            }
        }
        else if (reader.FileType == FileType.HygFile)
        {
            count = ExtractBlock(reader.BaseStream, root);
        }
        else
        {
            throw new InvalidDataException($"Unsupported Planet input: {reader.FileName}.");
        }
        return count;
    }

    internal static IEnumerable<(string SourcePath, long Offset, Stream Bundle)> ReadBundles(FileReader reader)
    {
        if (IsApk(reader))
        {
            using var apk = new ZipArchive(reader.BaseStream, ZipArchiveMode.Read, leaveOpen: true);
            foreach (var entry in GetArchiveBlocks(apk))
            {
                using var source = OpenArchiveBlock(entry);
                foreach (var bundle in ReadBlock(source, Path.Combine(reader.FullPath, entry.FullName)))
                {
                    yield return bundle;
                }
            }
        }
        else
        {
            foreach (var bundle in ReadBlock(reader.BaseStream, reader.FullPath))
            {
                yield return bundle;
            }
        }
    }

    private static IEnumerable<ZipArchiveEntry> GetArchiveBlocks(ZipArchive apk)
    {
        bool found = false;
        foreach (var entry in apk.Entries)
        {
            if (entry.FullName.StartsWith(ApkBlocksPath, StringComparison.Ordinal) && entry.Name.EndsWith(".blk", StringComparison.OrdinalIgnoreCase))
            {
                found = true;
                yield return entry;
            }
        }
        if (!found)
        {
            throw new InvalidDataException("No Planet resource blocks were found in the APK.");
        }
    }

    private static Stream OpenArchiveBlock(ZipArchiveEntry entry)
    {
        using var source = entry.Open();
        Stream buffer = entry.Length <= MemoryBufferLimit ? new MemoryStream((int)entry.Length) : OpenTemporaryBuffer();
        try
        {
            source.CopyTo(buffer);
            buffer.Position = 0;
            return buffer;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    private static FileStream OpenTemporaryBuffer() => new(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose);

    private static IEnumerable<(string SourcePath, long Offset, Stream Bundle)> ReadBlock(Stream source, string sourcePath)
    {
        while (source.Position < source.Length)
        {
            long offset = source.Position;
            using Stream output = source.Length - offset <= MemoryBufferLimit ? new MemoryStream() : OpenTemporaryBuffer();
            PlanetBundle.WriteUnityFs(source, output);
            output.Position = 0;
            yield return (sourcePath, offset, output);
        }
    }

    private static int ExtractBlock(Stream source, string outputPath)
    {
        int count = 0;
        while (source.Position < source.Length)
        {
            string name = $"{source.Position:X8}.bundle";
            if (WriteOutput(outputPath, name, output => PlanetBundle.WriteUnityFs(source, output)))
            {
                count++;
            }
        }
        return count;
    }

    private static int ExtractIndex(Stream source, long length, string outputPath)
    {
        return WriteOutput(outputPath, "resource_index.csv", output =>
        {
            using var writer = new StreamWriter(output, leaveOpen: true);
            PlanetIndex.WriteCsv(source, length, writer);
        }) ? 1 : 0;
    }

    private static bool WriteOutput(string directory, string name, Action<Stream> write)
    {
        Directory.CreateDirectory(directory);
        string target = Path.Combine(directory, name);
        string temporary = Path.Combine(directory, Path.GetRandomFileName());
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (stream)
            {
                write(stream);
            }
            try
            {
                File.Move(temporary, target);
                return true;
            }
            catch (IOException) when (File.Exists(target))
            {
                return false;
            }
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
