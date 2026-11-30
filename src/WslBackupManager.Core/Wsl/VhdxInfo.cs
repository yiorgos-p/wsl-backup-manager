using System.Buffers.Binary;

namespace WslBackupManager.Core.Wsl;

/// <summary>Reads the one number from a VHDX file that tells how large its disk may grow.</summary>
public static class VhdxInfo
{
    // [MS-VHDX]: the region table is at 192 KiB; its metadata region holds a table of items, one of which is the virtual disk size.
    private const int RegionTableOffset = 192 * 1024;
    private static readonly Guid MetadataRegion = new("8B7CA206-4790-4B9A-B8FE-575F050F886E");
    private static readonly Guid VirtualDiskSize = new("2FA54224-CD1B-4876-B211-5DBED83BF4B8");

    /// <summary>The size the disk can reach (not the space the file takes up now), or null if the file can't be read or isn't a VHDX.</summary>
    public static long? TryReadVirtualSize(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return ReadVirtualSize(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    internal static long? ReadVirtualSize(Stream file)
    {
        var signature = new byte[8];
        file.Position = 0;
        if (file.Read(signature) < 8 || !signature.AsSpan().SequenceEqual("vhdxfile"u8))
            return null;

        var table = new byte[16];
        file.Position = RegionTableOffset;
        if (file.Read(table) < 16 || !table.AsSpan(0, 4).SequenceEqual("regi"u8))
            return null;
        var entries = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(8));
        if (entries is 0 or > 2047)
            return null;

        long? metadataOffset = null;
        var entry = new byte[32];
        for (var i = 0; i < entries; i++)
        {
            if (file.Read(entry) < 32)
                return null;
            if (new Guid(entry.AsSpan(0, 16)) == MetadataRegion)
                metadataOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(entry.AsSpan(16));
        }
        if (metadataOffset is not { } start)
            return null;

        var header = new byte[32];
        file.Position = start;
        if (file.Read(header) < 32 || !header.AsSpan(0, 8).SequenceEqual("metadata"u8))
            return null;
        var items = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(10));
        for (var i = 0; i < items; i++)
        {
            if (file.Read(entry) < 32)
                return null;
            if (new Guid(entry.AsSpan(0, 16)) != VirtualDiskSize)
                continue;
            var itemOffset = BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(16));
            var value = new byte[8];
            file.Position = start + itemOffset;
            return file.Read(value) == 8 ? (long)BinaryPrimitives.ReadUInt64LittleEndian(value) : null;
        }
        return null;
    }
}
