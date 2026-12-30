using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Windocean;

internal enum RecycleOutcome { Moved, Skipped, Cancelled, Failed }

internal readonly record struct RecycleResult(RecycleOutcome Outcome, string? Detail = null);

internal static partial class WindowsRecycleBin
{
    private const string ExplorerPolicy = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    private const string BinSettings = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket";
    private static readonly Guid RecycleBinFolder = new("B7534046-3ECB-4C18-BE4E-64CD4CB7D6AC");
    private static readonly Guid TransferHandler = new("D5E346A1-F753-4932-B403-4574800E2498");

    internal static string? Restriction(string driveRoot, string volumeKey)
    {
        var volumeId = Path.GetFileName(volumeKey.TrimEnd(Path.DirectorySeparatorChar));
        var settingsKey = volumeId.StartsWith("Volume{", StringComparison.OrdinalIgnoreCase) ? volumeId[6..] : volumeId;
        if (Enabled(Registry.CurrentUser, ExplorerPolicy, "NoRecycleFiles") ||
            Enabled(Registry.LocalMachine, ExplorerPolicy, "NoRecycleFiles") ||
            Enabled(Registry.CurrentUser, BinSettings + @"\Volume\" + settingsKey, "NukeOnDelete"))
            return "The Recycle Bin is disabled by Windows settings for this drive.";

        var bin = new RecycleBinInfo { Size = (uint)Marshal.SizeOf<RecycleBinInfo>() };
        return SHQueryRecycleBinW(driveRoot, ref bin) < 0 ? "Windows could not verify a Recycle Bin on this drive." : null;
    }

    private static bool Enabled(RegistryKey hive, string path, string value)
    {
        using var key = hive.OpenSubKey(path);
        return key?.GetValue(value) is int setting && setting != 0;
    }

    internal static Task<RecycleResult> MoveAsync(ScanScope scope, StorageEntry file, string dataDirectory)
        => RunOnShellThread(() =>
        {
            try { return WindowsStorage.RecycleScannedFile(scope, file, dataDirectory); }
            catch (IOException ex) { return new(RecycleOutcome.Skipped, ex.Message); }
            catch (COMException ex) { return FromShell(ex.HResult, hasRecycledItem: false); }
        });

    private static Task<T> RunOnShellThread<T>(Func<T> operation)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.SetResult(operation()); }
            catch (Exception ex) { completion.SetException(ex); }
        })
        { IsBackground = true, Name = "WindOcean Recycle Bin" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    internal static RecycleResult Move(string filePath, Func<SafeFileHandle> openVerifiedFile)
    {
        IShellItem? source = null, parent = null, bin = null, recycled = null;
        ITransferSource? transfer = null;
        try
        {
            var shellItemId = typeof(IShellItem).GUID;
            SHCreateItemFromParsingName(filePath, IntPtr.Zero, in shellItemId, out source);
            const uint fileSystemPath = 0x80058000;
            source.GetDisplayName(fileSystemPath, out var nativePath);
            try
            {
                if (!string.Equals(filePath, Marshal.PtrToStringUni(nativePath), StringComparison.Ordinal))
                    throw new IOException("Windows resolved the file to a different path. Scan again to review it.");
            }
            finally { Marshal.FreeCoTaskMem(nativePath); }

            SHGetKnownFolderItem(in RecycleBinFolder, 0, IntPtr.Zero, in shellItemId, out bin);
            source.GetParent(out parent);
            var transferId = typeof(ITransferSource).GUID;
            parent.BindToHandler(IntPtr.Zero, in TransferHandler, in transferId, out var handler);
            transfer = (ITransferSource)handler;

            using var handle = openVerifiedFile();
            // Use the Shell's explicit recycle operation. The general delete operation can
            // fall back to irreversible deletion when a volume or file cannot be recycled.
            const uint recycleIfPossible = 0x80;
            var result = transfer.RecycleItem(source, bin, recycleIfPossible, out recycled);
            return FromShell(result, recycled is not null);
        }
        finally
        {
            if (recycled is not null) Marshal.ReleaseComObject(recycled);
            if (transfer is not null) Marshal.ReleaseComObject(transfer);
            if (bin is not null) Marshal.ReleaseComObject(bin);
            if (parent is not null) Marshal.ReleaseComObject(parent);
            if (source is not null) Marshal.ReleaseComObject(source);
        }
    }

    internal static RecycleResult FromShell(int result, bool hasRecycledItem) => unchecked((uint)result) switch
    {
        0x80270000 or 0x800704C7 or 0x80004004 => new(RecycleOutcome.Cancelled),
        0x00270005 => new(RecycleOutcome.Skipped, "Windows skipped the file."),
        0x80270002 or 0x80270021 or 0x80070005 => new(RecycleOutcome.Failed, "Windows denied access to the file or Recycle Bin."),
        _ when result >= 0 && hasRecycledItem => new(RecycleOutcome.Moved),
        _ => new(RecycleOutcome.Failed, $"Windows could not confirm that the file reached the Recycle Bin (0x{result:X8}).")
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct RecycleBinInfo
    {
        public uint Size;
        public long Bytes;
        public long Items;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHQueryRecycleBinW(string rootPath, ref RecycleBinInfo info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr context, in Guid iid, out IShellItem item);

    [DllImport("shell32.dll", ExactSpelling = true, PreserveSig = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void SHGetKnownFolderItem(in Guid folder, uint flags, IntPtr token, in Guid iid, out IShellItem item);

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr context, in Guid handler, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out object source);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint kind, out IntPtr text);
        [PreserveSig] int GetAttributes(uint mask, out uint attributes);
    }

    [ComImport, Guid("00ADB003-BDE9-45C6-8E29-D09F9353E108"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITransferSource
    {
        // The Shell interface declares these members before RecycleItem in its vtable.
        void Advise(IntPtr sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetProperties(IntPtr changes);
        void OpenItem(IShellItem item, uint flags, in Guid iid, out IntPtr opened);
        void MoveItem(IShellItem source, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name,
            uint flags, out IShellItem moved);
        [PreserveSig] int RecycleItem(IShellItem source, IShellItem destination, uint flags, out IShellItem recycled);
    }
}
