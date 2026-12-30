using System.Runtime.Versioning;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Windocean;

public sealed record PathRule(string Path, string Component, string? Layout = null, string? Setting = null,
    string? Subdirectory = null);
public sealed record AppRule(string Id, string Name, string Publisher, string[] RegistryNames, PathRule[] Paths);
public sealed record Ownership(string? ApplicationId, string Component, string Confidence, string Evidence, int Priority)
{
    internal string? Layout { get; init; }
    internal string? Root { get; init; }
}

[SupportedOSPlatform("windows")]
public sealed class Attribution
{
    private static readonly string Profile = ResolveDirectory(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    private static readonly string LocalData = ResolveDirectory(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
    private static readonly string RoamingData = ResolveDirectory(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
    private static readonly HashSet<string> BroadFolders = new(StringComparer.OrdinalIgnoreCase)
        { "Program Files", "Program Files (x86)", "ProgramData", "Users", "Windows", @"Windows\System32", @"Windows\SysWOW64", @"Windows\Installer" };
    private static readonly HashSet<string> DeveloperFolders = new(StringComparer.OrdinalIgnoreCase)
        { "node_modules", ".git", ".venv", "venv", ".cargo", ".next", "__pycache__" };
    private static readonly Regex DisplayIconPath = new(
        """^(?:"([^"]+\.(?:exe|dll|ico))"|([^"]+?\.(?:exe|dll|ico)))(?:\s*,\s*-?\d+)?$""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex UninstallExecutable = new(
        """^(?:"([^"]+\.exe)"|([^"]+?\.exe))(?:\s|$)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private readonly Dictionary<string, Ownership> matches = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ApplicationInfo> applications = new();
    private readonly AppRule? cargo;
    private readonly AppRule? comfy;
    private readonly AppRule? pnpm;
    private readonly string windows;
    private readonly string profile;
    private readonly string temp;
    private readonly string windowsTemp;
    private readonly string appData;

    public IEnumerable<ApplicationInfo> Applications => applications.Values;
    public string RuleVersion { get; }

    public Attribution(string? rulesDirectory) : this(rulesDirectory, Environment.GetEnvironmentVariable) { }

    internal Attribution(string? rulesDirectory, Func<string, string?> environment)
    {
        windows = ResolveDirectory(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        profile = Profile;
        temp = ResolveDirectory(Path.GetTempPath());
        windowsTemp = ResolveDirectory(Path.Join(windows, "Temp"));
        appData = ResolveDirectory(Path.Join(profile, "AppData"));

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
        RuleVersion = "windows-5-" + Convert.ToHexString(version.GetHashAndReset())[..12].ToLowerInvariant();
        cargo = rules.Find(rule => rule.Id == "cargo");
        comfy = rules.Find(rule => rule.Id == "comfyui");
        pnpm = rules.Find(rule => rule.Id == "pnpm");

        foreach (var rule in rules)
        {
            foreach (var item in rule.Paths)
            {
                if (item.Layout is not null)
                {
                    if (ToolStorageAttribution.Match(item, environment) is { Root: { } root } match)
                    {
                        applications.TryAdd(rule.Id, new(rule.Id, rule.Name, rule.Publisher, "Storage rules"));
                        Add(root, match with { ApplicationId = rule.Id });
                    }
                    continue;
                }
                if (ToolStorageAttribution.Expand(item.Path, environment) is not { } expanded) continue;
                foreach (var path in RuleDirectories(expanded))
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
                applications.TryAdd(id, new(id, canonical?.Name ?? display, canonical?.Publisher ?? publisher, "Windows Registry"));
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
        if (previous.Priority == owner.Priority && (previous.ApplicationId != owner.ApplicationId ||
            previous.Layout is not null && owner.Layout is not null && previous.Component != owner.Component))
            matches[path] = new(null, "Shared", "Ambiguous", $"Multiple apps claim {path}", owner.Priority);
    }

    public Ownership? Owner(string directory, Ownership? inherited)
    {
        if (!matches.TryGetValue(directory, out var owner))
        {
            var name = Path.GetFileName(directory.AsSpan());
            var rule = name.Equals("target", StringComparison.OrdinalIgnoreCase) ? cargo :
                name.Equals("models", StringComparison.OrdinalIgnoreCase) ? comfy :
                name.Equals(".pnpm-store", StringComparison.OrdinalIgnoreCase) ? pnpm : null;
            if (rule is not null)
            {
                owner = ToolStorageAttribution.MatchDiscoveredDirectory(rule.Id, directory);
                if (owner is not null) applications.TryAdd(rule.Id, new(rule.Id, rule.Name, rule.Publisher, "Storage rules"));
            }
        }
        return owner is not null && (inherited is null || owner.Priority >= inherited.Priority) ? owner : inherited;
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
        if (ToolStorageAttribution.Category(owner) is { } toolCategory) return toolCategory;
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

    public string FileCategory(string path, string name, string inherited, Ownership? owner = null) =>
        VirtualDiskDiscovery.IsDisk(name) ? VirtualDiskDiscovery.Category : ToolStorageAttribution.Category(owner) ?? inherited;

    internal Ownership? VirtualDiskOwner(VirtualDiskRegistration? disk)
    {
        var application = disk?.Owner switch
        {
            VirtualDiskDiscovery.Docker => new ApplicationInfo("docker", "Docker Desktop", "Docker", "Virtual disk discovery"),
            VirtualDiskDiscovery.Wsl => new ApplicationInfo("wsl", "Windows Subsystem for Linux", "Microsoft", "Virtual disk discovery"),
            _ => null
        };
        if (application is null || disk is null) return null;
        applications.TryAdd(application.Id, application);
        return new(application.Id, "Virtual disk", disk.Expected ? "High" : "Medium", disk.Source, 3);
    }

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
        const int maxWildcardDepth = 3;
        var directoriesLeft = 1000;
        return Expand(pattern, maxWildcardDepth);

        IEnumerable<string> Expand(string pattern, int wildcardDepth)
        {
            var wildcard = pattern.IndexOf('*');
            if (wildcard < 0)
            {
                var path = CleanPath(pattern);
                if (path is not null && Directory.Exists(path)) yield return path;
                yield break;
            }
            if (wildcardDepth == 0 || directoriesLeft == 0 || wildcard == 0 || pattern[wildcard - 1] != '\\' ||
                (wildcard + 1 < pattern.Length && pattern[wildcard + 1] != '\\') ||
                CleanPath(pattern[..wildcard]) is not { } parent) yield break;

            string[] children;
            try
            {
                children = Directory.EnumerateDirectories(parent, "*", new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    AttributesToSkip = WindowsStorage.SkippedAttributes
                }).Take(directoriesLeft).ToArray();
            }
            catch (Exception ex) when (IsPathError(ex)) { yield break; }

            foreach (var child in children)
            {
                if (directoriesLeft == 0) yield break;
                directoriesLeft--;
                foreach (var path in Expand(child + pattern[(wildcard + 1)..], wildcardDepth - 1)) yield return path;
            }
        }
    }

    private static string ResolveDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return path;
        var normalized = Path.TrimEndingDirectorySeparator(path);
        try { return WindowsStorage.ResolveRecoveryDirectory(normalized); }
        catch (Exception ex) when (IsPathError(ex)) { return normalized; }
    }

    internal static bool IsPathError(Exception ex) => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    internal static string? CleanPath(string value)
    {
        try
        {
            value = value.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(value) || value.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            var root = Path.GetPathRoot(path)!;
            return path.Length == root.Length || BroadFolders.Contains(path[root.Length..]) ||
                path.Equals(Profile, StringComparison.OrdinalIgnoreCase) || path.Equals(RoamingData, StringComparison.OrdinalIgnoreCase) ||
                path.Equals(LocalData, StringComparison.OrdinalIgnoreCase) ? null : path;
        }
        catch (ArgumentException) { return null; }
    }
}
