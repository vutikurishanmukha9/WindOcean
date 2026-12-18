using System.Runtime.Versioning;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Windocean;

public sealed record PathRule(string Path, string Component);
public sealed record AppRule(string Id, string Name, string Publisher, string[] RegistryNames, PathRule[] Paths);
public sealed record Ownership(string? ApplicationId, string Component, string Confidence, string Evidence, int Priority);

[SupportedOSPlatform("windows")]
public sealed class Attribution
{
    private static readonly string Profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string LocalData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly string RoamingData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private static readonly HashSet<string> BroadFolders = new(StringComparer.OrdinalIgnoreCase)
        { "Program Files", "Program Files (x86)", "ProgramData", "Users", "Windows", @"Windows\System32", @"Windows\SysWOW64", @"Windows\Installer" };
    private static readonly HashSet<string> DeveloperFolders = new(StringComparer.OrdinalIgnoreCase)
        { "node_modules", ".git", ".venv", "venv", ".cargo", "target", ".next", "__pycache__" };
    private static readonly Regex DisplayIconPath = new(
        """^(?:"([^"]+\.(?:exe|dll|ico))"|([^"]+?\.(?:exe|dll|ico)))(?:\s*,\s*-?\d+)?$""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex UninstallExecutable = new(
        """^(?:"([^"]+\.exe)"|([^"]+?\.exe))(?:\s|$)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private readonly Dictionary<string, Ownership> matches = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ApplicationInfo> applications = new();
    private readonly string windows;
    private readonly string profile;
    private readonly string temp;
    private readonly string windowsTemp;
    private readonly string appData;
    private readonly string packages;

    public IEnumerable<ApplicationInfo> Applications => applications.Values;
    public string RuleVersion { get; }

    public Attribution(string? rulesDirectory)
    {
        windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        profile = Profile;
        temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        windowsTemp = Path.Join(windows, "Temp");
        appData = Path.Join(profile, "AppData");
        packages = Path.Join(LocalData, "Packages");

        var rules = new List<AppRule>();
        using var version = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var assembly = typeof(Attribution).Assembly;
        string[] ruleFiles = [];
        if (rulesDirectory is null)
        {
            ruleFiles = assembly.GetManifestResourceNames()
                .Where(name => name.StartsWith("Windocean.Rules.", StringComparison.Ordinal))
                .ToArray();
        }
        else
        {
            try { ruleFiles = Directory.GetFiles(rulesDirectory, "*.json"); }
            catch (Exception ex) when (IsPathError(ex))
            {
                Trace.TraceWarning("Windocean could not read the attribution rule directory: {0}", ex.Message);
            }
        }
        foreach (var filename in ruleFiles.Order(StringComparer.Ordinal))
        {
            try
            {
                using var stream = rulesDirectory is null
                    ? assembly.GetManifestResourceStream(filename)!
                    : File.OpenRead(filename);
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                var content = buffer.ToArray();
                var parsed = JsonSerializer.Deserialize<AppRule[]>(content, options);
                if (parsed is null || parsed.Any(rule => rule is null || string.IsNullOrWhiteSpace(rule.Id)
                    || string.IsNullOrWhiteSpace(rule.Name) || rule.Publisher is null || rule.RegistryNames is null
                    || rule.Paths is null || rule.Paths.Any(path => path is null || string.IsNullOrWhiteSpace(path.Path)
                        || string.IsNullOrWhiteSpace(path.Component))))
                    throw new JsonException("A required rule field is missing.");
                version.AppendData(SHA256.HashData(content));
                rules.AddRange(parsed);
            }
            catch (Exception ex) when (ex is JsonException || IsPathError(ex))
            {
                Trace.TraceWarning("Windocean skipped attribution rules in {0}: {1}", filename, ex.Message);
            }
        }
        RuleVersion = "windows-3-" + Convert.ToHexString(version.GetHashAndReset())[..12].ToLowerInvariant();

        foreach (var rule in rules)
        {
            foreach (var item in rule.Paths)
            {
                foreach (var path in RuleDirectories(Environment.ExpandEnvironmentVariables(item.Path)))
                {
                    applications.TryAdd(rule.Id, new(rule.Id, rule.Name, rule.Publisher, "Known paths"));
                    Add(path, new(rule.Id, item.Component, "Medium", $"Known app path: {path}", 1));
                }
            }
        }

        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try { ReadRegistry(hive, view, rules); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    // Applications from an inaccessible registry view are left unattributed.
                }
            }
        }
    }

    private void ReadRegistry(RegistryHive hive, RegistryView view, IReadOnlyList<AppRule> rules)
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
                var location = CleanPath(entry.GetValue("InstallLocation") as string ?? "");
                var hasInstallLocation = location is not null && Directory.Exists(location);
                var path = hasInstallLocation ? location : RegistryFileDirectory(entry.GetValue("DisplayIcon") as string, DisplayIconPath)
                    ?? RegistryFileDirectory(entry.GetValue("UninstallString") as string, UninstallExecutable);
                if (path is null) continue;
                applications[id] = new(id, canonical?.Name ?? display, canonical?.Publisher ?? publisher, "Windows Registry");
                Add(path, hasInstallLocation
                    ? new(id, "Installation", "High", $"Registry install path: {path} ({hive}, {view})", 2)
                    : new(id, "Installation", "Low", $"Registry file directory: {path} ({hive}, {view})", 0));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // An individual registry entry can change or become inaccessible during enumeration.
            }
        }
    }

    private void Add(string path, Ownership owner)
    {
        if (!matches.TryGetValue(path, out var previous) || previous.Priority < owner.Priority)
        {
            matches[path] = owner;
            return;
        }
        if (previous.Priority == owner.Priority && previous.ApplicationId != owner.ApplicationId)
            matches[path] = new(null, "Shared", "Ambiguous", $"Multiple apps claim {path}", owner.Priority);
    }

    public Ownership? Owner(string directory, Ownership? inherited)
    {
        return matches.TryGetValue(directory, out var owner) && (inherited is null || owner.Priority >= inherited.Priority)
            ? owner : inherited;
    }

    public Ownership? ScopeOwner(string root)
    {
        var ancestors = new Stack<string>();
        for (var path = root; path is not null; path = Path.GetDirectoryName(path)) ancestors.Push(path);
        Ownership? owner = null;
        foreach (var path in ancestors) owner = Owner(path, owner);
        return owner;
    }

    public string DirectoryCategory(string path, string name, Ownership? owner, string inherited)
    {
        if (owner?.Component == "Shared") return "Shared files";
        if (owner?.Component == "Cache" || Within(path, temp) || Within(path, windowsTemp))
            return "Caches & temporary";
        if (owner?.Component is "Developer data" or "Extensions" || DeveloperFolders.Contains(name))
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

    private static string? RegistryFileDirectory(string? value, Regex format)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var match = format.Match(Environment.ExpandEnvironmentVariables(value.Trim()));
        if (!match.Success) return null;
        var file = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        if (!Path.IsPathFullyQualified(file) || file.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        var directory = CleanPath(Path.GetDirectoryName(file) ?? "");
        return directory is not null && File.Exists(file) ? directory : null;
    }

    private static IEnumerable<string> RuleDirectories(string pattern)
    {
        var wildcard = pattern.IndexOf('*');
        if (wildcard < 0)
        {
            var path = CleanPath(pattern);
            if (path is not null && Directory.Exists(path)) yield return path;
            yield break;
        }
        if (wildcard == 0 || pattern[wildcard - 1] != '\\' ||
            (wildcard + 1 < pattern.Length && pattern[wildcard + 1] != '\\') ||
            CleanPath(pattern[..wildcard]) is not { } parent) yield break;

        string[] children;
        try
        {
            children = Directory.GetDirectories(parent, "*", new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = WindowsStorage.SkippedAttributes
            });
        }
        catch (Exception ex) when (IsPathError(ex)) { yield break; }

        foreach (var child in children)
            foreach (var path in RuleDirectories(child + pattern[(wildcard + 1)..])) yield return path;
    }

    private static bool IsPathError(Exception ex) => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    private static string? CleanPath(string value)
    {
        try
        {
            value = value.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(value) || value.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
            var root = Path.GetPathRoot(path)!;
            return path.Length == root.Length || BroadFolders.Contains(path[root.Length..]) ||
                path.Equals(Profile, StringComparison.OrdinalIgnoreCase) || path.Equals(RoamingData, StringComparison.OrdinalIgnoreCase) ||
                path.Equals(LocalData, StringComparison.OrdinalIgnoreCase) ? null : path;
        }
        catch (ArgumentException) { return null; }
    }
}
