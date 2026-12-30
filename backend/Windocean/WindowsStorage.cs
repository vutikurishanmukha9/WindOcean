using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Windocean;

[SupportedOSPlatform("windows")]
public static class WindowsStorage
{
    internal static void SelectInExplorer(string path)
    {
        Marshal.ThrowExceptionForHR(SHParseDisplayName(path, IntPtr.Zero, out var item, 0, IntPtr.Zero));
        try { Marshal.ThrowExceptionForHR(SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0)); }
        finally { Marshal.FreeCoTaskMem(item); }
    }

    public static IReadOnlyList<DriveSummary> Drives(bool includeOtherLocal = false) => DriveInfo.GetDrives()
        .Where(d => d.DriveType == DriveType.Fixed ||
            (includeOtherLocal && d.DriveType is DriveType.Removable or DriveType.Ram))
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

    public static ScanScope GetScope(string selectedPath, string dataDirectory)
    {
        if (!Path.IsPathFullyQualified(selectedPath) || selectedPath.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException("Choose a folder on a local drive.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selectedPath));
        var driveRoot = Path.GetPathRoot(root)!;
        var driveType = new DriveInfo(driveRoot).DriveType;
        if (driveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram) ||
            Describe(driveRoot) is not { } drive)
            throw new IOException("Choose a ready local drive.");
        var relative = Path.GetRelativePath(dataDirectory, root);
        if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith("..\\", StringComparison.Ordinal))
            throw new IOException("Choose a folder outside the Windocean index.");
        var ancestors = new Stack<string>();
        for (var path = root; path is not null; path = Path.GetDirectoryName(path))
            ancestors.Push(path);
        foreach (var path in ancestors)
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.Directory) == 0 || !CanEnumerateDirectory(path, attributes))
                throw new IOException("The selected folder or its parent is a link or offline location.");
        }
        var volume = new StringBuilder(64);
        var volumeKey = GetVolumeNameForVolumeMountPointW(driveRoot, volume, (uint)volume.Capacity) ? volume.ToString() : null;
        return new(drive, root, volumeKey);
    }

    public readonly record struct FileIdentity(ulong Volume, ulong Low, ulong High);
    public readonly record struct FileMeasurement(long Logical, long Allocated, FileIdentity? Identity,
        string? StableIdentity, long ModifiedTicks, FileAttributes Attributes,
        CloudAvailability CloudState = CloudAvailability.None, bool AllocationKnown = true);

    private static readonly uint StandardInfoSize = (uint)Marshal.SizeOf<StandardInfo>();
    private static readonly uint CompressionInfoSize = (uint)Marshal.SizeOf<CompressionInfo>();
    private static readonly uint FileIdInfoSize = (uint)Marshal.SizeOf<NativeIdentity>();
    private static readonly uint BasicStatSize = (uint)Marshal.SizeOf<BasicStat>();
    private static readonly uint BasicInfoSize = (uint)Marshal.SizeOf<BasicInfo>();
    private const FileAttributes SpecialAllocation = FileAttributes.SparseFile | FileAttributes.Compressed;
    internal const FileAttributes OfflineAttributes = FileAttributes.Offline
        | (FileAttributes)0x00040000 | (FileAttributes)0x00400000; // Recall-on-open and recall-on-data-access.
    internal const FileAttributes SkippedAttributes = FileAttributes.ReparsePoint | OfflineAttributes;
    private const uint WofTag = 0x80000017, DedupTag = 0x80000013;
    private const uint CloudPlaceholder = 1, CloudPartial = 0x10, CloudPartiallyOnDisk = 0x20;
    private const int CloudInfoSize = 64 + 4096; // Fixed fields plus the maximum placeholder identity.
    private static volatile bool supportsByName = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100);

    internal static string ExtendedPath(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path :
        path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    public static bool TryMeasure(string path, FileAttributes attributes, out FileMeasurement measurement, out string reason) =>
        TryMeasure(path, attributes, out measurement, out reason, out _);

    internal static bool TryMeasure(string path, FileAttributes attributes, out FileMeasurement measurement,
        out string reason, out bool skipped)
    {
        measurement = default;
        reason = "";
        skipped = false;
        if ((attributes & FileAttributes.ReparsePoint) != 0 && TryReadCloudEntry(path, out var enumerated, out var cloudFlags) &&
            (enumerated.Attributes & FileAttributes.Directory) == 0)
        {
            measurement = MeasureCloud(path, enumerated, cloudFlags);
            return true;
        }
        if ((attributes & OfflineAttributes) != 0)
        {
            reason = "Offline entry with unknown local allocation";
            skipped = true;
            return false;
        }
        var nativePath = ExtendedPath(path);
        if ((attributes & (SpecialAllocation | SkippedAttributes)) == 0 && TryReadBasicStat(nativePath, out var stat))
        {
            if ((stat.Attributes & (OfflineAttributes | FileAttributes.Directory)) != 0)
            {
                reason = "The entry changed while it was being scanned.";
                return false;
            }

            attributes = stat.Attributes;
            if (stat.NumberOfLinks == 1 && (attributes & (SpecialAllocation | FileAttributes.ReparsePoint)) == 0 &&
                stat.EndOfFile >= 0 && stat.AllocationSize >= 0)
            {
                measurement = new(stat.EndOfFile, stat.AllocationSize, null,
                    Stable(stat.Identity.Volume, stat.Identity.Low, stat.Identity.High, stat.CreationTime),
                    Ticks(stat.LastWriteTime), attributes);
                return true;
            }
        }

        using var handle = OpenMetadata(nativePath);
        if (handle.IsInvalid || !GetBasicInfo(handle, 0, out var basic, BasicInfoSize) ||
            !GetStandardInfo(handle, 1, out var info, StandardInfoSize))
        {
            reason = new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()).Message;
            return false;
        }
        attributes = basic.Attributes;
        if (info.Directory != 0 || info.DeletePending != 0 || (attributes & OfflineAttributes) != 0)
        {
            reason = "The entry changed while it was being scanned.";
            return false;
        }
        uint reparseTag = 0;
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            const int fileAttributeTagInfo = 9;
            if (!GetAttributeTagInfo(handle, fileAttributeTagInfo, out var tag, 2 * sizeof(uint)))
            {
                reason = new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()).Message;
                return false;
            }
            reparseTag = tag.Tag;
            if (reparseTag is not (WofTag or DedupTag))
            {
                skipped = true;
                reason = "Linked or offline entry";
                return false;
            }
        }
        long allocated = info.AllocationSize;
        if (reparseTag == WofTag)
        {
            // CompactOS stores the compressed payload in a separate NTFS stream. WIM-backed files have no local payload.
            using var payload = OpenMetadata(nativePath + ":WofCompressedData:$DATA");
            if (!payload.IsInvalid && GetStandardInfo(payload, 1, out var payloadInfo, StandardInfoSize))
                // Windows can already include the backing stream in the unnamed stream's reported allocation.
                allocated = Math.Max(allocated, payloadInfo.AllocationSize);
            else if (!payload.IsInvalid || Marshal.GetLastPInvokeError() is not (2 or 3))
            {
                reason = "The Windows Overlay Filter allocation could not be read.";
                return false;
            }
        }
        else if (reparseTag == 0 && (attributes & SpecialAllocation) != 0)
        {
            // Query the real on-disk bytes from the same handle used for length and link identity.
            if (GetCompressionInfo(handle, 8, out var compression, CompressionInfoSize))
                allocated = compression.CompressedFileSize;
            else if (Marshal.GetLastPInvokeError() is not (1 or 50)) // ERROR_INVALID_FUNCTION, ERROR_NOT_SUPPORTED
            {
                reason = "The sparse or compressed allocation could not be read.";
                return false;
            }
        }
        FileIdentity? identity = null;
        var key = ReadFileIdentity(handle);
        var stable = key is { } value ? Stable(value.Volume, value.Low, value.High, basic.CreationTime) : null;
        if (info.NumberOfLinks > 1) identity = key;
        if (info.NumberOfLinks > 1 && identity is null)
        {
            reason = "The hard-link identity could not be read.";
            return false;
        }
        measurement = new(info.EndOfFile, allocated, identity, stable, Ticks(basic.LastWriteTime), attributes);
        return true;
    }

    internal static bool CanEnumerateDirectory(string path, FileAttributes attributes)
    {
        if ((attributes & OfflineAttributes) != 0) return false;
        return (attributes & FileAttributes.ReparsePoint) == 0 ||
            (TryReadCloudEntry(path, out var entry, out var flags) && (entry.Attributes & OfflineAttributes) == 0 &&
             (flags & (CloudPartial | CloudPartiallyOnDisk)) == 0);
    }

    private static bool TryReadCloudEntry(string path, out FindData entry, out uint flags)
    {
        flags = 0;
        var result = FindFirstFileW(ExtendedPath(path), out entry);
        if (result == new IntPtr(-1)) return false;
        FindClose(result);
        if ((entry.Attributes & FileAttributes.ReparsePoint) == 0) return false;
        flags = PlaceholderFlags(entry.Attributes, entry.Tag);
        return IsCloudPlaceholder(flags);
    }

    private static uint PlaceholderFlags(FileAttributes attributes, uint tag)
    {
        try { return CfGetPlaceholderStateFromAttributeTag(attributes, tag); }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { return 0; }
    }

    private static bool IsCloudPlaceholder(uint flags) => flags != uint.MaxValue && (flags & CloudPlaceholder) != 0;

    internal static CloudAvailability ClassifyCloud(uint flags, FileAttributes attributes, long? onDisk)
    {
        if (!IsCloudPlaceholder(flags)) return CloudAvailability.Unknown;
        if ((flags & CloudPartiallyOnDisk) == 0 && (attributes & OfflineAttributes) == 0)
            return (flags & CloudPartial) == 0 ? CloudAvailability.Local : CloudAvailability.Unknown;
        return onDisk switch
        {
            0 => CloudAvailability.OnlineOnly,
            > 0 => CloudAvailability.Partial,
            _ => CloudAvailability.Unknown
        };
    }

    private static FileMeasurement MeasureCloud(string path, FindData entry, uint flags)
    {
        var bytes = ((long)entry.SizeHigh << 32) | entry.SizeLow;
        var modified = ((long)entry.ModifiedHigh << 32) | entry.ModifiedLow;
        var unknown = new FileMeasurement(bytes, 0, null, null, Ticks(modified), entry.Attributes,
            ClassifyCloud(flags, entry.Attributes, null), AllocationKnown: false);

        // A metadata-only handle opens the reparse point with recall disabled. No file contents are read.
        using var handle = OpenMetadata(ExtendedPath(path));
        if (handle.IsInvalid || !GetAttributeTagInfo(handle, 9, out var tag, 2 * sizeof(uint)) ||
            tag.Tag != entry.Tag || (tag.Attributes & FileAttributes.Directory) != 0 ||
            !GetStandardInfo(handle, 1, out var info, StandardInfoSize) || info.Directory != 0 ||
            info.DeletePending != 0 || info.EndOfFile < 0 || !GetBasicInfo(handle, 0, out var basic, BasicInfoSize))
            return unknown;

        flags = PlaceholderFlags(tag.Attributes | (entry.Attributes & OfflineAttributes), tag.Tag);
        if (!IsCloudPlaceholder(flags)) return unknown with { CloudState = CloudAvailability.Unknown };
        var onDisk = ReadCloudAllocation(handle);
        var identity = ReadFileIdentity(handle);
        if (info.NumberOfLinks > 1 && identity is null) onDisk = null;
        var stable = identity is { } value ? Stable(value.Volume, value.Low, value.High, basic.CreationTime) : null;
        return new(info.EndOfFile, onDisk ?? 0, info.NumberOfLinks > 1 ? identity : null, stable,
            Ticks(basic.LastWriteTime), tag.Attributes | FileAttributes.ReparsePoint,
            ClassifyCloud(flags, tag.Attributes | (entry.Attributes & OfflineAttributes), onDisk), onDisk.HasValue);
    }

    private static long? ReadCloudAllocation(SafeFileHandle handle)
    {
        try
        {
            const int standardInfo = 1;
            var result = CfGetPlaceholderInfo(handle, standardInfo, out var info, CloudInfoSize, IntPtr.Zero);
            return result == 0 && info.OnDiskDataSize >= 0 ? info.OnDiskDataSize : null;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { return null; }
    }

    private static FileIdentity? ReadFileIdentity(SafeFileHandle handle)
    {
        if (GetIdentity(handle, 18, out var key, FileIdInfoSize))
            return new(key.Volume, key.Low, key.High);
        if (GetFileInformationByHandle(handle, out var legacy))
        {
            var index = ((ulong)legacy.FileIndexHigh << 32) | legacy.FileIndexLow;
            return new(legacy.Volume, index, 0);
        }
        return null;
    }

    private const FileAttributes ProtectedFileAttributes = SkippedAttributes | FileAttributes.Directory |
        FileAttributes.System | FileAttributes.ReadOnly;

    internal static bool CanRecycleScannedFile(StorageEntry file) => file is
    { Kind: "file", Identity.Length: > 0, ModifiedTicks: > 0, CloudState: 0, UnmeasuredFiles: 0 } &&
        ((FileAttributes)file.Attributes & ProtectedFileAttributes) == 0 && !VirtualDiskDiscovery.IsDisk(file.Path);

    internal static void ValidateRecycleTarget(ScanScope scope, StorageEntry file, string dataDirectory)
    {
        var driveRoot = CheckRecycleScope(scope, file, dataDirectory);
        using var handle = OpenStorageHandle(file.Path, directory: false, delete: true);
        ValidateRecycleFileHandle(file, handle);
        VerifyRecycleBin(scope, driveRoot);
    }

    internal static RecycleResult RecycleScannedFile(ScanScope scope, StorageEntry file, string dataDirectory)
    {
        var driveRoot = CheckRecycleScope(scope, file, dataDirectory);
        VerifyRecycleBin(scope, driveRoot);
        // Pin the path's ancestors so a junction or directory rename cannot redirect the Shell.
        var directories = new Stack<SafeFileHandle>();
        var paths = new Stack<string>();
        for (var path = Path.GetDirectoryName(file.Path); path is not null; path = Path.GetDirectoryName(path))
            paths.Push(path);
        try
        {
            foreach (var path in paths)
            {
                var directory = OpenStorageHandle(path, directory: true, delete: false, share: 3);
                directories.Push(directory);
                if (!MatchesStoragePath(directory, path) || !GetBasicInfo(directory, 0, out var basic, BasicInfoSize) ||
                    (basic.Attributes & (SkippedAttributes | FileAttributes.Directory)) != FileAttributes.Directory)
                    throw new IOException("The file is in a linked or unavailable folder. Scan again to review it.");
            }

            return WindowsRecycleBin.Move(file.Path, () =>
            {
                var handle = OpenStorageHandle(file.Path, directory: false, delete: false, share: 5);
                try
                {
                    ValidateRecycleFileHandle(file, handle);
                    return handle;
                }
                catch
                {
                    handle.Dispose();
                    throw;
                }
            });
        }
        finally
        {
            while (directories.TryPop(out var directory)) directory.Dispose();
        }
    }

    private static string CheckRecycleScope(ScanScope scope, StorageEntry file, string dataDirectory)
    {
        if (VirtualDiskDiscovery.IsDisk(file.Path))
            throw new IOException("Virtual disk files are read-only in WindOcean.");
        if (!CanRecycleScannedFile(file))
            throw new IOException("System, read-only, linked, offline, and unverified files cannot be recycled here.");

        var path = file.Path;
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            !string.Equals(path, Path.GetFullPath(path), StringComparison.Ordinal) ||
            !IsInside(scope.Root, path) || path[3..].Contains(':'))
            throw new IOException("The file is outside the scanned drive or folder.");

        var driveRoot = Path.GetPathRoot(path)!;
        if (new DriveInfo(driveRoot).DriveType != DriveType.Fixed)
            throw new IOException("Moving files to the Recycle Bin is available for fixed local drives.");
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (IsInside(dataDirectory, path) || IsInside(windows, path) || IsInside(Path.Combine(driveRoot, "$Recycle.Bin"), path) ||
            SystemStorage.IsManagedPath(path, windows, programFiles))
            throw new IOException("Windows and WindOcean storage locations are protected.");

        var current = GetScope(scope.Root, dataDirectory);
        if (scope.VolumeKey is null || !string.Equals(scope.VolumeKey, current.VolumeKey, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The volume could not be verified. Scan again to review this file.");
        return driveRoot;
    }

    private static void VerifyRecycleBin(ScanScope scope, string driveRoot)
    {
        if (WindowsRecycleBin.Restriction(driveRoot, scope.VolumeKey!) is { } restriction)
            throw new IOException(restriction);
    }

    internal static bool IsInside(string root, string path)
    {
        if (string.IsNullOrEmpty(root)) return false;
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(@"..\", StringComparison.Ordinal);
    }

    private static void ValidateRecycleFileHandle(StorageEntry file, SafeFileHandle handle)
    {
        if (!MatchesStoragePath(handle, file.Path) || !GetBasicInfo(handle, 0, out var basic, BasicInfoSize) ||
            !GetStandardInfo(handle, 1, out var info, StandardInfoSize) || ReadFileIdentity(handle) is not { } identity ||
            (basic.Attributes & ProtectedFileAttributes) != 0 || info.Directory != 0 || info.DeletePending != 0 ||
            Stable(identity.Volume, identity.Low, identity.High, basic.CreationTime) != file.Identity ||
            Ticks(basic.LastWriteTime) != file.ModifiedTicks || info.EndOfFile != file.LogicalBytes)
            throw new IOException("The file changed since the scan or is protected. Scan again to review it.");

        if (info.NumberOfLinks != 1)
            throw new IOException("WindOcean cannot recycle a file with multiple hard links.");
    }

    private static SafeFileHandle OpenMetadata(string path)
    {
        const uint readAttributes = 0x80, shareReadWriteDelete = 7, openExisting = 3;
        const uint openReparsePoint = 0x00200000, openNoRecall = 0x00100000;
        return CreateFileW(path, readAttributes, shareReadWriteDelete, IntPtr.Zero, openExisting,
            openReparsePoint | openNoRecall, IntPtr.Zero);
    }

    internal static string? RecoveryDirectoryIdentity(string path)
    {
        using var handle = OpenStorageHandle(path, directory: true, delete: false);
        if (!MatchesStoragePath(handle, path) || !GetBasicInfo(handle, 0, out var basic, BasicInfoSize) ||
            (basic.Attributes & (SkippedAttributes | FileAttributes.Directory)) != FileAttributes.Directory)
            throw new IOException("WindOcean could not verify the cache directory.");
        return GetIdentity(handle, 18, out var identity, FileIdInfoSize)
            ? Stable(identity.Volume, identity.Low, identity.High, basic.CreationTime) : null;
    }

    internal static string ResolveRecoveryDirectory(string path)
    {
        using var handle = OpenStorageHandle(path, directory: true, delete: false, followAlias: true);
        if (!GetBasicInfo(handle, 0, out var basic, BasicInfoSize) ||
            (basic.Attributes & (SkippedAttributes | FileAttributes.Directory)) != FileAttributes.Directory ||
            FinalRecoveryPath(handle) is not { } resolved)
            throw new IOException("Windocean could not resolve the recovery directory.");
        return resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + resolved[8..] :
            resolved.StartsWith(@"\\?\", StringComparison.Ordinal) ? resolved[4..] : resolved;
    }

    internal static RecoveryItem? InspectRecoveryFile(string path, RecoveryItem? approved = null)
    {
        using var handle = OpenStorageHandle(path, directory: false, delete: approved is not null);
        if (!MatchesStoragePath(handle, path)) return null;
        if (!GetBasicInfo(handle, 0, out var basic, BasicInfoSize) ||
            !GetStandardInfo(handle, 1, out var info, StandardInfoSize) ||
            !GetIdentity(handle, 18, out var identity, FileIdInfoSize))
            throw new IOException("The cache file could not be measured.");

        const FileAttributes unsupported = ProtectedFileAttributes | SpecialAllocation;
        if ((basic.Attributes & unsupported) != 0 || info.Directory != 0 || info.DeletePending != 0 ||
            info.NumberOfLinks != 1 || info.AllocationSize < 0 || info.EndOfFile < 0) return null;
        var stable = Stable(identity.Volume, identity.Low, identity.High, basic.CreationTime);
        if (stable is null) return null;
        var item = new RecoveryItem(path, path, info.AllocationSize, $"{stable}:{basic.LastWriteTime}:{info.EndOfFile}");
        if (approved is null) return item;
        if (item != approved) return null;
        MarkForDeletion(handle);
        return item;
    }

    private static void MarkForDeletion(SafeFileHandle handle)
    {
        const int fileDispositionInfo = 4;
        byte deleteFile = 1;
        if (!SetFileInformationByHandle(handle, fileDispositionInfo, ref deleteFile, 1))
            throw new IOException(new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()).Message);
    }

    private static SafeFileHandle OpenStorageHandle(string path, bool directory, bool delete, bool followAlias = false, uint? share = null)
    {
        const uint readAttributes = 0x80, deleteAccess = 0x10000, openExisting = 3;
        const uint openReparsePoint = 0x00200000, openNoRecall = 0x00100000, backupSemantics = 0x02000000;
        var handle = CreateFileW(ExtendedPath(path), readAttributes | (delete ? deleteAccess : 0), share ?? (delete ? 1u : 7u),
            IntPtr.Zero, openExisting, (followAlias ? 0 : openReparsePoint) | openNoRecall |
            (directory ? backupSemantics : 0), IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw new IOException(new System.ComponentModel.Win32Exception(error).Message);
    }

    private static bool MatchesStoragePath(SafeFileHandle handle, string path) =>
        string.Equals(FinalRecoveryPath(handle), ExtendedPath(path), StringComparison.OrdinalIgnoreCase);

    private static string? FinalRecoveryPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(512);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length >= buffer.Capacity && length <= 32768)
        {
            buffer = new StringBuilder((int)length + 1);
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        }
        return length > 0 && length < buffer.Capacity ? buffer.ToString() : null;
    }

    private static string? Stable(ulong volume, ulong low, ulong high, long created) =>
        (low | high) == 0 ? null : $"{volume:x}:{high:x16}{low:x16}:{created:x}";

    private static long Ticks(long fileTime) =>
        fileTime is > 0 and <= 2_650_467_743_999_999_999 ? DateTime.FromFileTimeUtc(fileTime).Ticks : 0;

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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FindData
    {
        public FileAttributes Attributes;
        public uint CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, ModifiedLow, ModifiedHigh;
        public uint SizeHigh, SizeLow, Tag, Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string AlternateName;
    }

    [StructLayout(LayoutKind.Sequential, Size = CloudInfoSize)]
    private struct CloudInfo
    {
        public long OnDiskDataSize;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr FindFirstFileW(string path, out FindData data);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr handle);

    [DllImport("cldapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint CfGetPlaceholderStateFromAttributeTag(FileAttributes attributes, uint tag);

    [DllImport("cldapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CfGetPlaceholderInfo(SafeFileHandle file, int infoClass, out CloudInfo info,
        int length, IntPtr returnedLength);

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
    private struct BasicInfo
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public FileAttributes Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo
    {
        public FileAttributes Attributes;
        public uint Tag;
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
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string root, StringBuilder volume, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetBasicInfo(SafeFileHandle handle, int kind, out BasicInfo info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAttributeTagInfo(SafeFileHandle handle, int kind, out AttributeTagInfo info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetStandardInfo(SafeFileHandle handle, int kind, out StandardInfo info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCompressionInfo(SafeFileHandle handle, int kind, out CompressionInfo info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIdentity(SafeFileHandle handle, int kind, out NativeIdentity info, uint size);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref byte info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out LegacyIdentity info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHParseDisplayName(string name, IntPtr context, out IntPtr item, uint mask, IntPtr attributes);

    [DllImport("shell32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHOpenFolderAndSelectItems(IntPtr item, uint count, IntPtr children, uint flags);
}
