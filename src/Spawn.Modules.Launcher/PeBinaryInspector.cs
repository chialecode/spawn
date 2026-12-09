using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace Spawn.Modules.Launcher;

/// <summary>
/// Read-only, pure-managed PE header and resource-table summary produced by <see cref="PeBinaryInspector"/>.
/// </summary>
internal readonly record struct PeBinaryInfo(
    bool IsValidPe,
    Subsystem Subsystem,
    bool HasEmbeddedIconGroup);

/// <summary>
/// Pure-managed <see cref="PEReader"/> inspector that reads PE <see cref="Subsystem"/> (GUI vs. CUI console)
/// and verifies embedded Win32 <c>RT_GROUP_ICON</c> (resource type 14) entries without loading the executable,
/// invoking Win32 P/Invoke, or buffering large game binaries into memory.
/// </summary>
internal static class PeBinaryInspector
{
    private const uint RtGroupIconTypeId = 14;
    private const uint HighBitMask = 0x8000_0000;
    private const int MaxRootResourceEntries = 2048;

    public static PeBinaryInfo Inspect(string? exeFullPath)
    {
        if (string.IsNullOrWhiteSpace(exeFullPath))
        {
            return default;
        }

        try
        {
            if (!File.Exists(exeFullPath))
            {
                return default;
            }

            using var fs = new FileStream(
                exeFullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            if (fs.Length < 64)
            {
                return default;
            }

            using var peReader = new PEReader(fs, PEStreamOptions.LeaveOpen);
            PEHeader? peHeader = peReader.PEHeaders.PEHeader;
            if (peHeader is null)
            {
                return default;
            }

            Subsystem subsystem = peHeader.Subsystem;
            bool hasIconGroup = HasEmbeddedGroupIcon(fs, peReader.PEHeaders, peHeader.ResourceTableDirectory);
            return new PeBinaryInfo(IsValidPe: true, Subsystem: subsystem, HasEmbeddedIconGroup: hasIconGroup);
        }
        catch
        {
            return default;
        }
    }

    public static bool HasEmbeddedIconResource(string? exeFullPath) =>
        Inspect(exeFullPath).HasEmbeddedIconGroup;

    public static bool IsConsoleSubsystem(string? exeFullPath)
    {
        PeBinaryInfo info = Inspect(exeFullPath);
        return info.IsValidPe && info.Subsystem == Subsystem.WindowsCui;
    }

    private static bool HasEmbeddedGroupIcon(
        FileStream fs,
        PEHeaders headers,
        DirectoryEntry resourceDir)
    {
        if (resourceDir.RelativeVirtualAddress <= 0 || resourceDir.Size < 16)
        {
            return false;
        }

        if (!headers.TryGetDirectoryOffset(resourceDir, out int rsrcFileOffset) || rsrcFileOffset < 0)
        {
            return false;
        }

        long fileLength = fs.Length;
        if (rsrcFileOffset + 16L > fileLength)
        {
            return false;
        }

        Span<byte> dirHeader = stackalloc byte[16];
        if (!TryReadExactAt(fs, rsrcFileOffset, dirHeader))
        {
            return false;
        }

        ushort namedCount = BinaryPrimitives.ReadUInt16LittleEndian(dirHeader.Slice(12, 2));
        ushort idCount = BinaryPrimitives.ReadUInt16LittleEndian(dirHeader.Slice(14, 2));
        int totalEntries = namedCount + idCount;
        if (totalEntries <= 0 || totalEntries > MaxRootResourceEntries)
        {
            return false;
        }

        long entriesStart = rsrcFileOffset + 16L;
        int entriesByteLen = totalEntries * 8;
        if (entriesStart + entriesByteLen > fileLength)
        {
            return false;
        }

        byte[] entriesBuf = new byte[entriesByteLen];
        if (!TryReadExactAt(fs, entriesStart, entriesBuf))
        {
            return false;
        }

        // ID entries follow named entries in IMAGE_RESOURCE_DIRECTORY.
        for (int i = namedCount; i < totalEntries; i++)
        {
            int entryPos = i * 8;
            uint nameOrId = BinaryPrimitives.ReadUInt32LittleEndian(entriesBuf.AsSpan(entryPos, 4));
            if ((nameOrId & HighBitMask) != 0 || (nameOrId & 0xFFFF) != RtGroupIconTypeId)
            {
                continue;
            }

            uint offsetToData = BinaryPrimitives.ReadUInt32LittleEndian(entriesBuf.AsSpan(entryPos + 4, 4));
            if ((offsetToData & HighBitMask) == 0)
            {
                // Unexpected leaf directly at type level; treat as non-standard/absent.
                return false;
            }

            long childOffset = rsrcFileOffset + (long)(offsetToData & ~HighBitMask);
            if (childOffset < rsrcFileOffset || childOffset + 16L > fileLength)
            {
                return false;
            }

            Span<byte> childHeader = stackalloc byte[16];
            if (!TryReadExactAt(fs, childOffset, childHeader))
            {
                return false;
            }

            ushort childNamed = BinaryPrimitives.ReadUInt16LittleEndian(childHeader.Slice(12, 2));
            ushort childIds = BinaryPrimitives.ReadUInt16LittleEndian(childHeader.Slice(14, 2));
            return (childNamed + childIds) > 0;
        }

        return false;
    }

    private static bool TryReadExactAt(FileStream fs, long offset, Span<byte> destination)
    {
        if (offset < 0 || offset + destination.Length > fs.Length)
        {
            return false;
        }

        fs.Seek(offset, SeekOrigin.Begin);
        int totalRead = 0;
        while (totalRead < destination.Length)
        {
            int read = fs.Read(destination[totalRead..]);
            if (read <= 0)
            {
                return false;
            }

            totalRead += read;
        }

        return true;
    }
}
