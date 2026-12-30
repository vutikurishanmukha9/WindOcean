using System.IO;
using Dapper;

namespace Windocean;

internal enum SystemStorageSettings { None, Storage, StorageRecommendations, Power, About, InstalledApps }

internal sealed record SystemStorageLocation(string Name, string? Path, bool IsFolder, string Explanation,
    SystemStorageSettings Settings = SystemStorageSettings.None, bool WindowsReportsSize = false);

internal sealed record SystemStorageFinding(SystemStorageLocation Location, string Coverage, string Note,
    long? LogicalBytes = null, long? MeasuredBytes = null)
{
    public string Name => Location.Name;
}

internal static class SystemStorage
{
    internal static IReadOnlyList<SystemStorageLocation> ForScope(string scope) =>
        ForScope(scope, Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));

    internal static IReadOnlyList<SystemStorageLocation> ForScope(string scope, string windows, string programFiles)
    {
        var drive = Path.GetPathRoot(scope);
        if (string.IsNullOrEmpty(drive)) return [];
        var systemVolume = string.Equals(drive, Path.GetPathRoot(windows), StringComparison.OrdinalIgnoreCase);
        var locations = new List<SystemStorageLocation>();
        if (systemVolume && WindowsStorage.IsInside(scope, drive))
            locations.Add(new("Windows reserved storage", null, false,
                "Windows reserves space for updates, temporary files and caches. In Storage, open System & reserved to see the Windows-reported amount.",
                SystemStorageSettings.Storage, WindowsReportsSize: true));
        if (systemVolume)
        {
            locations.Add(new("Windows component store (WinSxS)", Path.Combine(windows, "WinSxS"), true,
                "Apparent size adds up the files listed under WinSxS. Hard links can share one physical copy, and WindOcean assigns that allocation to the first path it scans. Windows manages component servicing and rollback.",
                SystemStorageSettings.Storage));
            locations.Add(new("Hibernation file", Path.Combine(drive, "hiberfil.sys"), false,
                "Windows uses this file to save memory state for hibernation. On supported devices, Control Panel → Power Options contains the Hibernate controls.",
                SystemStorageSettings.Power));
        }

        locations.Add(new("Paging file", Path.Combine(drive, "pagefile.sys"), false,
            "Windows uses the paging file for virtual memory and some crash dumps. In About, open Advanced system settings, then Performance → Settings → Advanced → Virtual memory.",
            SystemStorageSettings.About));
        if (systemVolume)
            locations.Add(new("Windows swap file", Path.Combine(drive, "swapfile.sys"), false,
                "Windows manages this file as part of virtual memory. Windows shows device and advanced system settings in About.",
                SystemStorageSettings.About));

        locations.Add(new("Previous Windows installation", Path.Combine(drive, "Windows.old"), true,
            "This folder can hold files needed to go back to a previous Windows version. Removing Previous Windows installation(s) in Windows prevents that rollback.",
            SystemStorageSettings.StorageRecommendations));

        if (systemVolume)
            locations.Add(new("Windows Update download cache", Path.Combine(windows, "SoftwareDistribution", "Download"), true,
                "Windows Update uses this location to stage downloads. Windows lists eligible update cleanup in Storage under Temporary files.",
                SystemStorageSettings.Storage));

        var standardApps = string.Equals(Path.GetPathRoot(programFiles), drive, StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(programFiles, "WindowsApps") : Path.Combine(drive, "WindowsApps");
        locations.Add(new("Protected Store and Xbox apps", standardApps, true,
            "WindowsApps can contain Store and Xbox packages. Manage Store apps in Installed apps and game installs in the Xbox app.",
            SystemStorageSettings.InstalledApps));
        locations.Add(new("Xbox games folder", Path.Combine(drive, "XboxGames"), true,
            "This is a common Xbox installation folder. The Xbox app shows the actual locations and lets you manage game installs.",
            SystemStorageSettings.InstalledApps));
        locations.Add(new("System protection and restore points", Path.Combine(drive, "System Volume Information"), true,
            "This protected location can contain restore points and other Windows data. Search Start for Create a restore point to open System Protection. Removing restore points reduces your recovery options.",
            WindowsReportsSize: true));

        if (systemVolume)
        {
            foreach (var service in new[] { "LocalService", "NetworkService" })
                locations.Add(new($"{service} temporary files", Path.Combine(windows, "ServiceProfiles", service, "AppData", "Local", "Temp"),
                    true, "Windows services use this area for temporary files. The current Windows account may have limited access to service data."));
        }

        return locations.Where(location => location.Path is null || WindowsStorage.IsInside(scope, location.Path) ||
            (location.IsFolder && WindowsStorage.IsInside(location.Path, scope))).ToArray();
    }

    internal static bool IsManagedPath(string path, string windows, string programFiles)
    {
        var drive = Path.GetPathRoot(path);
        return !string.IsNullOrEmpty(drive) && (ForScope(drive, windows, programFiles).Any(location =>
            location.Path is { } locationPath && WindowsStorage.IsInside(locationPath, path)) ||
            WindowsStorage.IsInside(Path.Combine(drive, "WindowsApps"), path));
    }

    internal static (string Label, string Uri)? SettingsLink(SystemStorageSettings settings) => settings switch
    {
        SystemStorageSettings.Storage => ("Open Windows Storage", "ms-settings:storagesense"),
        SystemStorageSettings.StorageRecommendations => ("Open cleanup recommendations", "ms-settings:storagerecommendations"),
        SystemStorageSettings.Power => ("Open power settings", "ms-settings:powersleep"),
        SystemStorageSettings.About => ("Open Windows About", "ms-settings:about"),
        SystemStorageSettings.InstalledApps => ("Open Installed apps", "ms-settings:appsfeatures"),
        _ => null
    };
}

public sealed partial class ScanStore
{
    internal IReadOnlyList<SystemStorageFinding> ReadSystemStorage(ScanStatus scan, IReadOnlyList<ScanIssue> issues,
        IReadOnlyList<SystemStorageLocation> locations)
    {
        if (locations.Count == 0) return [];
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: true);
        var scopeEntry = db.QuerySingleOrDefault<StorageEntry>($"""
            SELECT {EntryColumns} FROM entries
            WHERE scanId = @scanId AND id = 1 AND kind = 'directory' AND {VisibleEntries}
            """, new { scanId = scan.Id }, transaction);
        if (scopeEntry is null) return [];

        var entries = new Dictionary<string, StorageEntry?>(StringComparer.OrdinalIgnoreCase) { [scan.Root] = scopeEntry };
        var omittedIssues = scan.Issues + scan.ReparsePoints > issues.Count;
        var results = new List<SystemStorageFinding>(locations.Count);
        foreach (var location in locations)
        {
            if (location.WindowsReportsSize)
            {
                results.Add(new(location, "Unknown", "Windows manages the allocation for this item separately."));
                continue;
            }

            var path = location.Path!;
            var subset = WindowsStorage.IsInside(path, scan.Root) && !string.Equals(scan.Root, path, StringComparison.OrdinalIgnoreCase);
            var measuredPath = subset ? scan.Root : path;
            var issue = issues.FirstOrDefault(row => WindowsStorage.IsInside(row.Path, measuredPath) ||
                location.IsFolder && WindowsStorage.IsInside(measuredPath, row.Path));
            var entry = FindEntry(measuredPath, location.IsFolder ? "directory" : "file");
            if (entry is null)
            {
                results.Add(issue is not null
                    ? new(location, "Unknown", "The scan could not read or include this location.")
                    : new(location, "Not observed", "This scan recorded no matching entry."));
                continue;
            }

            var gap = issue is not null || entry.UnmeasuredFiles > 0 || (location.IsFolder && omittedIssues);
            if (gap && entry.AllocatedBytes == 0 && entry.LogicalBytes == 0)
            {
                results.Add(new(location, "Unknown", "The scan had coverage gaps and could not verify the size."));
                continue;
            }

            var coverage = subset ? "Selected folder only" : gap ? "Measured portion" : "Measured in scan";
            var note = subset ? $"This scan covers {scan.Root} within this location." +
                (gap ? " The selected folder also had coverage gaps." : "") :
                gap ? "The scan had coverage gaps. The amounts shown cover the entries WindOcean measured." :
                "Amounts come from the saved scan and are included in its totals.";
            results.Add(new(location, coverage, note, entry.LogicalBytes, entry.LocalAllocatedBytes));
        }
        return results;

        StorageEntry? FindEntry(string path, string kind)
        {
            if (entries.TryGetValue(path, out var cached))
                return cached?.Kind == kind ? cached : null;
            var parent = Path.GetDirectoryName(path);
            if (parent is null || !WindowsStorage.IsInside(scan.Root, parent) ||
                FindEntry(parent, "directory") is not { } directory) return null;
            var entry = db.QueryFirstOrDefault<StorageEntry>($"""
                SELECT {EntryColumns} FROM entries
                WHERE scanId = @scanId AND parentId = @parentId AND kind = @kind AND name = @name COLLATE WINDOWS_NOCASE
                ORDER BY name = @name COLLATE BINARY DESC, id LIMIT 1
                """, new { scanId = scan.Id, parentId = directory.Id, kind, name = Path.GetFileName(path) }, transaction);
            entries[path] = entry;
            return entry;
        }
    }
}
