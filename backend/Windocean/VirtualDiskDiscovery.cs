using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;

namespace Windocean;

internal sealed record VirtualDiskRegistration(string Path, string Owner, string Name, string Source, bool Expected = true);

internal sealed record VirtualDiskFinding(string Path, string Owner, string Name, string Source, long? FileBytes,
    long? HostBytes, string? Identity, string Coverage, long? GrowthBytes = null)
{
    public VirtualDiskFinding() : this("", "", "", "", null, null, null, "") { }
}

[SupportedOSPlatform("windows")]
internal static class VirtualDiskDiscovery
{
    internal const string Wsl = "WSL";
    internal const string Docker = "Docker Desktop";
    internal const string Unknown = "Unknown";
    internal const string Category = "Virtual disks";
    private const string LxssPath = @"Software\Microsoft\Windows\CurrentVersion\Lxss";
    private const int MaxSettingsBytes = 1024 * 1024;

    internal static bool IsDisk(string path) => path.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".vhd", StringComparison.OrdinalIgnoreCase);

    internal static IEnumerable<VirtualDiskRegistration> Discover()
    {
        var registrations = ReadWslRegistrations();
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var registration in registrations) yield return registration;
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        foreach (var registration in DockerLocations(local, ReadDockerSettings(roaming), programData))
            yield return registration;
    }

    internal static VirtualDiskRegistration? RegisteredWsl(string? name, string? basePath, string? fileName, int version)
    {
        var root = LocalPath(basePath);
        if (version != 2 || string.IsNullOrWhiteSpace(name) || root is null) return null;
        fileName ??= "ext4.vhdx";
        if (!IsDisk(fileName) || fileName.IndexOfAny(['\\', '/', ':']) >= 0 ||
            LocalPath(Path.Join(root, fileName)) is not { } disk) return null;
        var dockerName = name.Equals("docker-desktop", StringComparison.OrdinalIgnoreCase) ? "Docker Desktop engine disk" :
            name.Equals("docker-desktop-data", StringComparison.OrdinalIgnoreCase) ? "Docker Desktop data disk" : null;
        return new(disk, dockerName is null ? Wsl : Docker, dockerName ?? name, "WSL distribution registration");
    }

    private static List<VirtualDiskRegistration> ReadWslRegistrations()
    {
        var result = new List<VirtualDiskRegistration>();
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(LxssPath);
            if (key is null) return result;
            foreach (var id in key.GetSubKeyNames())
            {
                if (!Guid.TryParse(id, out _)) continue;
                try
                {
                    using var registration = key.OpenSubKey(id);
                    if (registration?.GetValue("Version") is not int version) continue;
                    var disk = RegisteredWsl(registration.GetValue("DistributionName") as string,
                        registration.GetValue("BasePath") as string, registration.GetValue("VhdFileName") as string, version);
                    if (disk is not null) result.Add(disk);
                }
                catch (Exception ex) when (Attribution.IsPathError(ex)) { }
            }
        }
        catch (Exception ex) when (Attribution.IsPathError(ex)) { }
        return result;
    }

    internal sealed record DockerSettings(string? WslDirectory, string? DataDirectory, bool? WslEngineEnabled);

    internal static IEnumerable<VirtualDiskRegistration> DockerLocations(string localData, DockerSettings? settings,
        string? programData = null)
    {
        var defaultRoot = LocalPath(localData);
        if (settings?.WslEngineEnabled != false)
        {
            var location = settings?.WslDirectory ?? settings?.DataDirectory;
            var isCustom = !string.IsNullOrWhiteSpace(location);
            var root = isCustom ? LocalPath(location) :
                defaultRoot is null ? null : Path.Join(defaultRoot, @"Docker\wsl");
            if (root is not null)
            {
                var evidence = isCustom ? "Docker Desktop disk location setting" : "Docker Desktop default disk location";
                yield return new(Path.Join(root, @"disk\docker_data.vhdx"), Docker, "Docker Desktop data disk", evidence, Expected: false);
                yield return new(Path.Join(root, @"data\docker_data.vhdx"), Docker, "Docker Desktop data disk", evidence, Expected: false);
                if (isCustom)
                {
                    yield return new(Path.Join(root, "docker_data.vhdx"), Docker, "Docker Desktop data disk", evidence, Expected: false);
                    yield return new(Path.Join(root, @"DockerDesktopWSL\disk\docker_data.vhdx"), Docker, "Docker Desktop data disk",
                        evidence, Expected: false);
                }
            }
            if (settings?.WslDirectory is null && isCustom && defaultRoot is not null)
            {
                // Some backends keep a VM data folder setting while the WSL disk stays at its default location.
                yield return new(Path.Join(defaultRoot, @"Docker\wsl\disk\docker_data.vhdx"), Docker,
                    "Docker Desktop data disk", "Docker Desktop default disk location", Expected: false);
                yield return new(Path.Join(defaultRoot, @"Docker\wsl\data\docker_data.vhdx"), Docker,
                    "Docker Desktop data disk", "Docker Desktop default disk location", Expected: false);
            }
        }
        if (LocalPath(settings?.DataDirectory) is { } vmRoot)
            yield return new(Path.Join(vmRoot, "DockerDesktop.vhdx"), Docker, "Docker Desktop virtual machine disk",
                "Docker Desktop disk location setting", Expected: false);
        if (LocalPath(programData) is { } common)
            yield return new(Path.Join(common, @"DockerDesktop\vm-data\DockerDesktop.vhdx"), Docker,
                "Docker Desktop Hyper-V disk", "Docker Desktop default disk location", Expected: false);
        if (defaultRoot is not null)
            yield return new(Path.Join(defaultRoot, @"Docker\vm-data\DockerDesktop.vhdx"), Docker,
                "Docker Desktop VMM disk", "Docker Desktop default disk location", Expected: false);
    }

    private static DockerSettings? ReadDockerSettings(string roaming)
    {
        if (LocalPath(roaming) is not { } root) return null;
        foreach (var name in new[] { "settings-store.json", "settings.json" })
        {
            var path = Path.Join(root, "Docker", name);
            if (!IsLocalSettingsFile(path)) continue;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length is 0 or > MaxSettingsBytes) return null;
                var bytes = new byte[(int)stream.Length];
                stream.ReadExactly(bytes);
                if (stream.ReadByte() != -1) return null;
                ReadOnlyMemory<byte> data = bytes;
                if (data.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) data = data[3..];
                using var json = JsonDocument.Parse(data);
                return ParseDockerSettings(json.RootElement);
            }
            catch (Exception ex) when (ex is JsonException || Attribution.IsPathError(ex)) { return null; }
        }
        return null;
    }

    internal static DockerSettings? ParseDockerSettings(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        string? wsl = null, data = null;
        bool? enabled = null;
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name.Equals("customWslDistroDir", StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.String) wsl = property.Value.GetString();
            else if (property.Name.Equals("dataFolder", StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.String) data = property.Value.GetString();
            else if (property.Name.Equals("wslEngineEnabled", StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False) enabled = property.Value.GetBoolean();
        }
        return new(string.IsNullOrWhiteSpace(wsl) ? null : wsl, string.IsNullOrWhiteSpace(data) ? null : data, enabled);
    }

    private static bool IsLocalSettingsFile(string path)
    {
        try
        {
            if ((File.GetAttributes(WindowsStorage.ExtendedPath(path)) &
                (WindowsStorage.SkippedAttributes | FileAttributes.Directory)) != 0) return false;
            for (var parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
                if ((File.GetAttributes(WindowsStorage.ExtendedPath(parent)) &
                    (WindowsStorage.SkippedAttributes | FileAttributes.Directory)) != FileAttributes.Directory) return false;
            return true;
        }
        catch (Exception ex) when (Attribution.IsPathError(ex) || ex is ArgumentException) { return false; }
    }

    private static string? LocalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            path = Environment.ExpandEnvironmentVariables(path.Trim());
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
            if (!Path.IsPathFullyQualified(path) || path.Length < 3 || path[1] != ':' || path.AsSpan(2).Contains(':'))
                return null;
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException || Attribution.IsPathError(ex)) { return null; }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class VirtualDiskScan
{
    private readonly Dictionary<string, VirtualDiskRegistration> registrations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, VirtualDiskFinding> findings = new(StringComparer.OrdinalIgnoreCase);

    internal VirtualDiskScan(string scope, IEnumerable<VirtualDiskRegistration> discovered)
    {
        foreach (var disk in discovered)
        {
            if (!WindowsStorage.IsInside(scope, disk.Path)) continue;
            if (registrations.TryAdd(disk.Path, disk)) continue;
            var existing = registrations[disk.Path];
            if (existing.Owner != disk.Owner || existing.Expected && disk.Expected && existing.Name != disk.Name)
                registrations[disk.Path] = new(disk.Path, VirtualDiskDiscovery.Unknown, Path.GetFileName(disk.Path),
                    "Conflicting owner registrations", existing.Expected || disk.Expected);
        }
    }

    internal VirtualDiskRegistration? Record(string path, WindowsStorage.FileMeasurement? measurement, bool shared = false)
    {
        registrations.TryGetValue(path, out var registration);
        var coverage = measurement is null ? "File could not be measured" :
            shared ? "Allocation already counted through a hard link" :
            !measurement.Value.AllocationKnown ? "Windows allocation unavailable" : "Measured in this scan";
        long? allocation = !shared && measurement is { AllocationKnown: true } value ? value.Allocated : null;
        findings[path] = new(path, registration?.Owner ?? VirtualDiskDiscovery.Unknown,
            registration?.Name ?? Path.GetFileName(path), registration?.Source ?? "Owner could not be verified",
            measurement?.Logical, allocation, measurement?.StableIdentity, coverage);
        return registration;
    }

    internal IEnumerable<VirtualDiskFinding> Finish()
    {
        foreach (var disk in registrations.Values)
            if (disk.Expected && !findings.ContainsKey(disk.Path))
                findings.Add(disk.Path, new(disk.Path, disk.Owner, disk.Name, disk.Source, null, null, null,
                    "Registered disk was outside the measured paths"));
        return findings.Values;
    }
}
