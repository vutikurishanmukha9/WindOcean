using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace Windocean;

public sealed record PathRule(string Path, string Component);
public sealed record AppRule(string Id, string Name, string Publisher, string[] RegistryNames, PathRule[] Paths);
public sealed record Ownership(string ApplicationId, string Component, string Confidence);

[SupportedOSPlatform("windows")]
public sealed class Attribution
{
    private readonly Dictionary<string, Ownership> matches = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> sharedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ApplicationInfo> applications = new();
    private readonly string windows;
    private readonly string profile;
    private readonly string temp;
    private readonly string windowsTemp;
    private readonly string appData;
    private readonly string packages;

    public IEnumerable<ApplicationInfo> Applications => applications.Values;

    public Attribution(string rulesDirectory)
    {
        windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        windowsTemp = Path.Join(windows, "Temp");
        appData = Path.Join(profile, "AppData");
        packages = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");

        var rules = Directory.EnumerateFiles(rulesDirectory, "*.json")
            .Order(StringComparer.Ordinal)
            .SelectMany(path => JsonSerializer.Deserialize<AppRule[]>(File.ReadAllText(path),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [])
            .ToArray();

        foreach (var rule in rules)
        {
            foreach (var item in rule.Paths)
            {
                var path = CleanPath(Environment.ExpandEnvironmentVariables(item.Path));
                if (path is null || !Directory.Exists(path)) continue;
                applications.TryAdd(rule.Id, new(rule.Id, rule.Name, rule.Publisher, "Known paths"));
                Add(path, new(rule.Id, item.Component, "High"));
            }
        }

        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                ReadRegistry(hive, view, rules);
        }
    }

    private void ReadRegistry(RegistryHive hive, RegistryView view, AppRule[] rules)
    {
        using var baseKey = RegistryKey.OpenBaseKey(hive, view);
        using var uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
        if (uninstall is null) return;
        foreach (var name in uninstall.GetSubKeyNames())
        {
            try
            {
                using var entry = uninstall.OpenSubKey(name);
                if (entry?.GetValue("DisplayName") is not string display || string.IsNullOrWhiteSpace(display)
                    || entry.GetValue("SystemComponent") is 1) continue;
                display = display.Trim();
                var publisher = (entry.GetValue("Publisher") as string ?? "").Trim();
                var canonical = rules.FirstOrDefault(r => r.RegistryNames.Contains(display, StringComparer.OrdinalIgnoreCase));
                var id = canonical?.Id ?? Convert.ToHexString(SHA256.HashData(
                    Encoding.UTF8.GetBytes((publisher + "|" + display).ToUpperInvariant())))[..24].ToLowerInvariant();
                applications[id] = new(id, canonical?.Name ?? display, canonical?.Publisher ?? publisher, "Windows Registry");
                if (entry.GetValue("InstallLocation") is string location && CleanPath(location) is { } path)
                    Add(path, new(id, "Installation", "High"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // An individual registry entry can change or become inaccessible during enumeration.
            }
        }
    }

    private void Add(string path, Ownership owner)
    {
        if (sharedPaths.Contains(path)) return;
        if (matches.TryGetValue(path, out var previous))
        {
            if (previous.ApplicationId == owner.ApplicationId) return;
            matches.Remove(path);
            sharedPaths.Add(path);
            return;
        }
        matches.Add(path, owner);
    }

    public Ownership? Owner(string directory, Ownership? inherited)
    {
        if (sharedPaths.Contains(directory)) return null;
        return matches.TryGetValue(directory, out var owner) ? owner : inherited;
    }

    public string DirectoryCategory(string path, string name, Ownership? owner, string inherited)
    {
        if (owner?.Component == "Cache" || Within(path, temp) || Within(path, windowsTemp))
            return "Caches & temporary";
        if (owner?.Component is "Developer data" or "Extensions" || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
            || name.Equals(".git", StringComparison.OrdinalIgnoreCase) || name.Equals(".venv", StringComparison.OrdinalIgnoreCase))
            return "Developer storage";
        if (inherited == "Developer storage") return inherited;
        if (owner is not null) return "Applications";
        if (Within(path, windows) || name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase)
            || name.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase)) return "Windows & system";
        if (inherited == "Windows & system") return inherited;
        if (Within(path, appData)) return "App data";
        if (Within(path, profile)) return "Personal files";
        return inherited;
    }

    public string FileCategory(string path, string name, string inherited) =>
        inherited != "Caches & temporary" && name.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase) && Within(path, packages)
            ? "Developer storage" : inherited;

    private static bool Within(string path, string root) => root.Length > 0 &&
        path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
        (path.Length == root.Length || root[^1] == Path.DirectorySeparatorChar || path[root.Length] == Path.DirectorySeparatorChar);

    private static string? CleanPath(string value)
    {
        try
        {
            value = value.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(value) || value.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
            var root = Path.GetPathRoot(path)!;
            var broad = new[]
            {
                Path.Combine(root, "Program Files"), Path.Combine(root, "Program Files (x86)"),
                Path.Combine(root, "ProgramData"), Path.Combine(root, "Users"), Path.Combine(root, "Windows"),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            };
            return path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                broad.Contains(path, StringComparer.OrdinalIgnoreCase) ? null : path;
        }
        catch (ArgumentException) { return null; }
    }
}
