using System.Runtime.InteropServices;

namespace Windocean;

internal sealed record RecycledItem(string? Identity, string Name, string? OriginalFolder,
    DateTime? DeletedAtUtc, long? Bytes, bool IsFolder)
{
    public DateTime? DeletedAt => DeletedAtUtc?.ToLocalTime();
}

internal enum RestoreRecycledItemOutcome { Requested, Unavailable, Cancelled }

internal static partial class WindowsRecycleBin
{
    private static readonly Guid EnumItemsHandler = new("94F60519-2850-4924-AA5A-D15E84868039");
    private static readonly Guid ContextMenuHandler = new("3981E225-F559-11D3-8E3A-00C04F6837D5");

    internal static Task<IReadOnlyList<RecycledItem>> ReadContentsAsync() =>
        RunOnShellThread<IReadOnlyList<RecycledItem>>(() =>
            ReadItems().OrderByDescending(item => item.DeletedAtUtc).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray());

    internal static Task<RestoreRecycledItemOutcome> RestoreAsync(RecycledItem selected, IntPtr owner) =>
        RunOnShellThread(() =>
        {
            if (selected.Identity is null) return RestoreRecycledItemOutcome.Unavailable;
            var outcome = RestoreRecycledItemOutcome.Unavailable;
            ReadItems((item, current) =>
            {
                // A recycled copy can share its original name and folder with other copies.
                if (current != selected) return false;
                outcome = RequestRestore(item, owner);
                return true;
            });
            return outcome;
        });

    private static List<RecycledItem> ReadItems(Func<IShellItem, RecycledItem, bool>? stopAfter = null)
    {
        var propertyKeys = new RecycledPropertyKeys();
        var result = new List<RecycledItem>();
        var shellItemId = typeof(IShellItem).GUID;
        SHGetKnownFolderItem(in RecycleBinFolder, 0, IntPtr.Zero, in shellItemId, out var bin);
        try
        {
            var enumId = typeof(IEnumShellItems).GUID;
            bin.BindToHandler(IntPtr.Zero, in EnumItemsHandler, in enumId, out var handler);
            try
            {
                var items = (IEnumShellItems)handler;
                while (true)
                {
                    var status = items.Next(1, out var item, out var fetched);
                    Marshal.ThrowExceptionForHR(status);
                    if (fetched == 0 || item is null) break;
                    try
                    {
                        var entry = ReadItem(item, propertyKeys);
                        if (stopAfter is null) result.Add(entry);
                        else if (stopAfter(item, entry)) break;
                    }
                    finally { Marshal.ReleaseComObject(item); }
                }
            }
            finally { Marshal.ReleaseComObject(handler); }
        }
        finally { Marshal.ReleaseComObject(bin); }
        return result;
    }

    private static RecycledItem ReadItem(IShellItem item, RecycledPropertyKeys keys)
    {
        string? name = null;
        try
        {
            item.GetDisplayName(0, out var text);
            try { name = Marshal.PtrToStringUni(text); }
            finally { Marshal.FreeCoTaskMem(text); }
        }
        catch (COMException) { }

        const uint folderAttribute = 0x20000000;
        var isFolder = item.GetAttributes(folderAttribute, out var attributes) >= 0 && (attributes & folderAttribute) != 0;
        string? originalFolder = null;
        DateTime? dateDeleted = null;
        long? size = null;
        if (item is IShellItemProperties properties)
        {
            if (keys.OriginalFolder is { } from && properties.GetString(in from, out var location) >= 0)
            {
                try { originalFolder = Marshal.PtrToStringUni(location); }
                finally { Marshal.FreeCoTaskMem(location); }
            }
            if (keys.DateDeleted is { } deleted && properties.GetFileTime(in deleted, out var timestamp) >= 0 && timestamp > 0)
            {
                try { dateDeleted = DateTime.FromFileTimeUtc(timestamp); }
                catch (ArgumentOutOfRangeException) { }
            }
            if (!isFolder && keys.Size is { } length && properties.GetUInt64(in length, out var bytes) >= 0 && bytes <= long.MaxValue)
                size = (long)bytes;
        }
        var identity = string.IsNullOrEmpty(name) || string.IsNullOrEmpty(originalFolder) ? null : ReadIdentity(item);
        return new(identity, name ?? "Unavailable item", originalFolder, dateDeleted, size, isFolder);
    }

    private static string? ReadIdentity(IShellItem item)
    {
        if (SHGetIDListFromObject(item, out var id) < 0 || id == IntPtr.Zero) return null;
        try
        {
            return EncodeIdentifier(id, ILGetSize(id));
        }
        finally { Marshal.FreeCoTaskMem(id); }
    }

    internal static string? EncodeIdentifier(IntPtr id, uint length)
    {
        if (id == IntPtr.Zero || length is < 2 or > 65_536) return null;
        var bytes = new byte[length];
        Marshal.Copy(id, bytes, 0, bytes.Length);
        return Convert.ToBase64String(bytes);
    }

    private static RestoreRecycledItemOutcome RequestRestore(IShellItem item, IntPtr owner)
    {
        var menuId = typeof(IContextMenu).GUID;
        item.BindToHandler(IntPtr.Zero, in ContextMenuHandler, in menuId, out var handler);
        try
        {
            var menu = (IContextMenu)handler;
            var popup = CreatePopupMenu();
            if (popup == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            try
            {
                Marshal.ThrowExceptionForHR(menu.QueryContextMenu(popup, 0, 1, 0x7FFF, 0));
                var verb = Marshal.StringToCoTaskMemAnsi("undelete");
                try
                {
                    const uint noAsync = 0x100;
                    var command = new InvokeCommandInfo
                    {
                        Size = Marshal.SizeOf<InvokeCommandInfo>(),
                        Mask = noAsync,
                        Owner = owner,
                        Verb = verb,
                        Show = 1
                    };
                    var status = menu.InvokeCommand(in command);
                    if (unchecked((uint)status) is 0x800704C7 or 0x80004004 or 0x80270000)
                        return RestoreRecycledItemOutcome.Cancelled;
                    Marshal.ThrowExceptionForHR(status);
                    return RestoreRecycledItemOutcome.Requested;
                }
                finally { Marshal.FreeCoTaskMem(verb); }
            }
            finally { DestroyMenu(popup); }
        }
        finally { Marshal.ReleaseComObject(handler); }
    }

    private sealed class RecycledPropertyKeys
    {
        internal readonly PropertyKey? OriginalFolder = Find("System.Recycle.DeletedFrom");
        internal readonly PropertyKey? DateDeleted = Find("System.Recycle.DateDeleted");
        internal readonly PropertyKey? Size = Find("System.Size");

        private static PropertyKey? Find(string name) => PSGetPropertyKeyFromName(name, out var key) >= 0 ? key : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid Format; public uint Id; }

    [StructLayout(LayoutKind.Sequential)]
    private struct InvokeCommandInfo
    {
        public int Size;
        public uint Mask;
        public IntPtr Owner, Verb, Parameters, Directory;
        public int Show;
        public uint HotKey;
        public IntPtr Icon;
    }

    [DllImport("propsys.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int PSGetPropertyKeyFromName(string name, out PropertyKey key);

    [DllImport("shell32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHGetIDListFromObject([MarshalAs(UnmanagedType.IUnknown)] object item, out IntPtr id);

    [DllImport("shell32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint ILGetSize(IntPtr id);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool DestroyMenu(IntPtr menu);

    [ComImport, Guid("70629033-E363-4A28-A567-0DB78006E6D7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumShellItems
    {
        [PreserveSig] int Next(uint count, out IShellItem? item, out uint fetched);
    }

    [ComImport, Guid("7E9FB0D3-919F-4307-AB2E-9B1860310C93"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemProperties
    {
        // Reserved vtable slots for the IShellItem base and unused IShellItem2 members.
        void _VtblGap1_12();
        [PreserveSig] int GetFileTime(in PropertyKey key, out long timestamp);
        void _VtblGap2_1();
        [PreserveSig] int GetString(in PropertyKey key, out IntPtr text);
        void _VtblGap3_1();
        [PreserveSig] int GetUInt64(in PropertyKey key, out ulong value);
    }

    [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(IntPtr menu, uint index, uint firstId, uint lastId, uint flags);
        [PreserveSig] int InvokeCommand(in InvokeCommandInfo command);
    }
}
