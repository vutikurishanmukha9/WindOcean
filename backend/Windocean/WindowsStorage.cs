using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Windocean;

[SupportedOSPlatform("windows")]
public static class WindowsStorage
{
    public static IReadOnlyList<DriveSummary> Drives() => DriveInfo.GetDrives()
        .Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram)
        .Select(d => Describe(d.Name)).OfType<DriveSummary>()
        .OrderBy(d => d.Root, StringComparer.OrdinalIgnoreCase).ToArray();

    public static DriveSummary? Describe(string root)
    {
        try
        {
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return null;
            var label = drive.VolumeLabel;
            if (string.IsNullOrWhiteSpace(label))
                label = drive.Name.Equals(Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase)
                    ? "Windows" : "Local Disk";
            return new(drive.Name, label, drive.DriveFormat, drive.TotalSize, drive.TotalFreeSpace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public readonly record struct FileIdentity(ulong Volume, ulong Low, ulong High);
    public readonly record struct FileMeasurement(long Logical, long Allocated, FileIdentity? Identity);

    private static readonly uint StandardInfoSize = (uint)Marshal.SizeOf<StandardInfo>();
    private static readonly uint CompressionInfoSize = (uint)Marshal.SizeOf<CompressionInfo>();
    private static readonly uint FileIdInfoSize = (uint)Marshal.SizeOf<NativeIdentity>();
    private static readonly uint BasicStatSize = (uint)Marshal.SizeOf<BasicStat>();
    private const FileAttributes SpecialAllocation = FileAttributes.SparseFile | FileAttributes.Compressed;
    internal const FileAttributes SkippedAttributes = FileAttributes.ReparsePoint | FileAttributes.Offline
        | (FileAttributes)0x00040000 | (FileAttributes)0x00400000; // Recall-on-open and recall-on-data-access.
    private static volatile bool supportsByName = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100);

    public static bool TryMeasure(string path, FileAttributes attributes, out FileMeasurement measurement, out string reason)
    {
        measurement = default;
        reason = "";
        var nativePath = @"\\?\" + path;
        if ((attributes & (SpecialAllocation | SkippedAttributes)) == 0 && TryReadBasicStat(nativePath, out var stat))
        {
            if ((stat.Attributes & (SkippedAttributes | FileAttributes.Directory)) != 0)
            {
                reason = "The entry changed while it was being scanned.";
                return false;
            }

            attributes = stat.Attributes;
            if (stat.NumberOfLinks == 1 && (attributes & SpecialAllocation) == 0 &&
                stat.EndOfFile >= 0 && stat.AllocationSize >= 0)
            {
                measurement = new(stat.EndOfFile, stat.AllocationSize, null);
                return true;
            }
        }

        const uint readAttributes = 0x80, shareReadWriteDelete = 7, openExisting = 3;
        const uint openReparsePoint = 0x00200000, openNoRecall = 0x00100000;
        using var handle = CreateFileW(nativePath, readAttributes, shareReadWriteDelete, IntPtr.Zero, openExisting,
            openReparsePoint | openNoRecall, IntPtr.Zero);
        if (handle.IsInvalid || !GetStandardInfo(handle, 1, out var info, StandardInfoSize))
        {
            reason = new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()).Message;
            return false;
        }
        if (info.Directory != 0 || info.DeletePending != 0)
        {
            reason = "The entry changed while it was being scanned.";
            return false;
        }
        long allocated = info.AllocationSize;
        if ((attributes & SpecialAllocation) != 0)
        {
            // Query the real on-disk bytes from the same handle used for length and link identity.
            if (!GetCompressionInfo(handle, 8, out var compression, CompressionInfoSize))
            {
                reason = "The sparse or compressed allocation could not be read.";
                return false;
            }
            allocated = compression.CompressedFileSize;
        }
        FileIdentity? identity = null;
        if (info.NumberOfLinks > 1)
        {
            if (GetIdentity(handle, 18, out var key, FileIdInfoSize))
                identity = new(key.Volume, key.Low, key.High);
            else if (GetFileInformationByHandle(handle, out var legacy))
                identity = new(legacy.Volume, ((ulong)legacy.FileIndexHigh << 32) | legacy.FileIndexLow, 0);
            else
            {
                reason = "The hard-link identity could not be read.";
                return false;
            }
        }
        measurement = new(info.EndOfFile, allocated, identity);
        return true;
    }

    private static bool TryReadBasicStat(string path, out BasicStat stat)
    {
        const int fileStatBasicByNameInfo = 3;
        stat = default;
        if (!supportsByName) return false;
        try
        {
            return GetFileInformationByName(path, fileStatBasicByNameInfo, out stat, BasicStatSize);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            supportsByName = false;
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicStat
    {
        public long FileId, CreationTime, LastAccessTime, LastWriteTime, ChangeTime, AllocationSize, EndOfFile;
        public FileAttributes Attributes;
        public uint ReparseTag, NumberOfLinks, DeviceType, DeviceCharacteristics, Reserved;
        public NativeIdentity Identity;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInfo
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CompressionInfo
    {
        public long CompressedFileSize;
        public ushort CompressionFormat;
        public byte CompressionUnitShift, ChunkShift, ClusterShift, Reserved1, Reserved2, Reserved3;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeIdentity
    {
        public ulong Volume;
        public ulong Low;
        public ulong High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LegacyIdentity
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh, Volume,
            FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("api-ms-win-core-file-l2-1-4.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByName(string path, int informationClass, out BasicStat info, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetStandardInfo(SafeFileHandle handle, int kind, out StandardInfo info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCompressionInfo(SafeFileHandle handle, int kind, out CompressionInfo info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIdentity(SafeFileHandle handle, int kind, out NativeIdentity info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out LegacyIdentity info);
}
