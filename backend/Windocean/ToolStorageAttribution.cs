using System.Runtime.Versioning;
using System.Text.Json;

namespace Windocean;

[SupportedOSPlatform("windows")]
internal static class ToolStorageAttribution
{
    private const int VerifiedPriority = 3;
    private const int ProbeLimit = 96;
    private const string Incomplete = "Incomplete downloads";
    private const string BlobPrefix = "sha256-";
    private const int BlobNameLength = 7 + 64;
    private const string PartialSuffix = "-partial";

    internal static Ownership? Match(PathRule rule, Func<string, string?> environment)
    {
        var location = Expand(rule.Path, environment);
        if (location is null) return null;

        var evidence = rule.Path.StartsWith('%') ? rule.Path[..(rule.Path.IndexOf('%', 1) + 1)] : "Known location";
        if (rule.Setting is { } key)
        {
            location = ReadSetting(location, key);
            evidence = Path.GetFileName(rule.Path) + " (" + key + ")";
        }
        if (location is null || Attribution.CleanPath(location) is not { } localRoot) return null;
        if (rule.Subdirectory is { } subdirectory) localRoot = Path.Join(localRoot, subdirectory);
        if (Attribution.CleanPath(localRoot) is not { } root || !IsLocalDirectory(root)) return null;

        var verified = rule.Layout switch
        {
            "cargo-target" => IsCargoTarget(root),
            "cargo-registry" => HasDirectory(root, "cache") || HasDirectory(root, "src") || HasDirectory(root, "index"),
            "android-sdk" => IsAndroidSdk(root),
            "android-avd" => Children(root, true).Any(path =>
                path.EndsWith(".avd", StringComparison.OrdinalIgnoreCase) && HasFile(path, "config.ini")),
            "gradle-cache" => Children(root, true).Any(IsGradleCache),
            "gradle-wrapper" => Children(root, true).Any(path => Path.GetFileName(path).StartsWith("gradle-", StringComparison.OrdinalIgnoreCase)),
            "pnpm-store" => IsPnpmVersion(root) || Children(root, true).Any(IsPnpmVersion),
            "pip-cache" => HasDirectory(root, "http-v2") || HasDirectory(root, "http") || HasDirectory(root, "wheels"),
            "uv-cache" => HasFile(root, "CACHEDIR.TAG") && Children(root, true).Any(path => IsUvCache(Path.GetFileName(path))),
            "hf-hub" => Children(root, true).Any(path => IsHubRepository(Path.GetFileName(path)) &&
                (HasDirectory(path, "blobs") || HasDirectory(path, "snapshots") || HasDirectory(path, "refs"))),
            "ollama-models" => HasDirectory(root, "blobs") && (HasDirectory(root, "manifests") ||
                Children(Path.Join(root, "blobs"), false, "sha256-*").Any(path => IsOllamaBlob(Path.GetFileName(path)))),
            "lm-models" => Children(root, true).SelectMany(path => Children(path, true)).Take(ProbeLimit)
                .Any(path => Children(path, false, "*.gguf").Any(file => Path.GetExtension(file).Equals(".gguf", StringComparison.OrdinalIgnoreCase))),
            "comfy-models" => HasComfyModels(root),
            "nvidia-shader" or "nvidia-driver" or "nvidia-updater" => !IsEnvironmentRoot(rule.Path),
            _ => false
        };
        if (!verified) return null;

        // Environment settings and on-disk conventions can indicate ownership without proving it.
        var confidence = rule.Setting is not null || rule.Layout!.StartsWith("nvidia-", StringComparison.Ordinal) ||
            evidence is not ("%USERPROFILE%" or "%LOCALAPPDATA%" or "Known location")
            ? "Medium" : "High";
        return new(null, rule.Component, confidence, $"{evidence} · recognized {rule.Component.ToLowerInvariant()} location: {root}",
            VerifiedPriority)
        { Root = root, Layout = rule.Layout };
    }

    internal static Ownership? MatchDiscoveredDirectory(string app, string directory) => app switch
    {
        "cargo" => CargoProject(directory),
        "comfyui" => ComfyProject(directory),
        "pnpm" when Attribution.CleanPath(directory) is not null && IsLocalDirectory(directory) &&
            (IsPnpmVersion(directory) || Children(directory, true).Any(IsPnpmVersion)) =>
            new("pnpm", "Package store cache", "Medium", $"Recognized pnpm store layout: {directory}", VerifiedPriority)
            { Root = directory, Layout = "pnpm-store" },
        _ => null
    };

    private static Ownership? CargoProject(string target)
    {
        var parent = Path.GetDirectoryName(target);
        return parent is not null && HasFile(parent, "Cargo.toml") && IsCargoTarget(target)
            ? new("cargo", "Build outputs", "High", $"Cargo.toml and Cargo build layout: {target}", VerifiedPriority)
            { Root = target, Layout = "cargo-target" }
            : null;
    }

    private static Ownership? ComfyProject(string models)
    {
        var parent = Path.GetDirectoryName(models);
        return parent is not null && HasFile(parent, "main.py") && HasDirectory(parent, "comfy") &&
            HasFile(parent, @"comfy\model_management.py") &&
            HasFile(parent, "folder_paths.py") && HasComfyModels(models)
            ? new("comfyui", "Model library data", "High", $"ComfyUI installation and model folders: {models}", VerifiedPriority)
            { Root = models, Layout = "comfy-models" }
            : null;
    }

    internal static Ownership? FileOwner(string directory, string name, Ownership? owner)
    {
        if (owner is not { Layout: { } layout, Root: { } root }) return owner;

        string? incompleteEvidence;
        switch (layout)
        {
            case "hf-hub":
                if (!name.EndsWith(".incomplete", StringComparison.OrdinalIgnoreCase) ||
                    !Path.GetFileName(directory).Equals("blobs", StringComparison.OrdinalIgnoreCase)) return owner;
                var repo = Path.GetDirectoryName(directory);
                incompleteEvidence = repo is not null && IsHubRepository(Path.GetFileName(repo)) &&
                    root.Equals(Path.GetDirectoryName(repo), StringComparison.OrdinalIgnoreCase)
                    ? "Hugging Face cache blob uses its incomplete download naming pattern." : null;
                break;
            case "ollama-models":
                if (directory.Length != root.Length + 6 || !directory.EndsWith(@"\blobs", StringComparison.OrdinalIgnoreCase) ||
                    !directory.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                    !IsOllamaBlob(name)) return owner;
                if (name.Length == BlobNameLength) return owner with { Component = "Model library" };
                incompleteEvidence = "Ollama model blob uses its incomplete download naming pattern.";
                break;
            case "lm-models":
                return Path.GetExtension(name).Equals(".gguf", StringComparison.OrdinalIgnoreCase)
                    ? owner with { Component = "Model library" } : owner;
            case "comfy-models":
                return IsModelExtension(Path.GetExtension(name))
                    ? owner with { Component = "Model library" } : owner;
            case "nvidia-updater":
                return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                    (name.Contains("-desktop-", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("-notebook-", StringComparison.OrdinalIgnoreCase))
                    ? owner with { Component = "Driver downloads" } : owner;
            default:
                return owner;
        }

        return incompleteEvidence is not null
            ? owner with { Component = Incomplete, Evidence = incompleteEvidence }
            : owner;
    }

    internal static string? Category(Ownership? owner) => owner?.Layout switch
    {
        "cargo-target" or "cargo-registry" or "android-sdk" or "android-avd" => "Developer storage",
        "gradle-cache" or "gradle-wrapper" or "pnpm-store" or "pip-cache" or "uv-cache" or "nvidia-shader" => "Caches & temporary",
        "nvidia-driver" or "nvidia-updater" => "GPU storage",
        "hf-hub" when owner.Component == Incomplete => "Incomplete AI downloads",
        "hf-hub" => "AI download cache",
        "ollama-models" when owner.Component == Incomplete => "Incomplete AI downloads",
        "ollama-models" or "lm-models" or "comfy-models" => "Local AI models",
        _ => null
    };

    internal static string? Expand(string pattern, Func<string, string?> environment)
    {
        if (!pattern.Contains('%')) return pattern;
        var expanded = new System.Text.StringBuilder();
        var offset = 0;
        for (var start = pattern.IndexOf('%'); start >= 0; start = pattern.IndexOf('%', offset))
        {
            var end = pattern.IndexOf('%', start + 1);
            if (end <= start + 1 || environment(pattern[(start + 1)..end]) is not { } variable) return null;
            var value = variable.Trim().Trim('"');
            if (value.Length == 0 || (start == 0 && (!Path.IsPathFullyQualified(value) || value.StartsWith(@"\\", StringComparison.Ordinal))))
                return null;
            expanded.Append(pattern, offset, start - offset).Append(value);
            offset = end + 1;
            if ((value.EndsWith('\\') || value.EndsWith('/')) && offset < pattern.Length && pattern[offset] is '\\' or '/') offset++;
        }
        return expanded.Append(pattern, offset, pattern.Length - offset).ToString();
    }

    private static bool IsEnvironmentRoot(string pattern) => pattern.StartsWith('%') && pattern.IndexOf('%', 1) == pattern.Length - 1;

    private static string? ReadSetting(string filename, string property)
    {
        const int maxBytes = 64 * 1024;
        if (Attribution.CleanPath(filename) is not { } path || !IsLocalFile(path)) return null;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length is 0 or > maxBytes) return null;
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            if (file.ReadByte() != -1) return null;
            var content = bytes.AsMemory();
            if (content.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) content = content[3..];
            using var json = JsonDocument.Parse(content);
            return json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty(property, out var setting) && setting.ValueKind == JsonValueKind.String
                ? setting.GetString() : null;
        }
        catch (Exception ex) when (ex is JsonException || Attribution.IsPathError(ex)) { return null; }
    }

    private static bool IsLocalDirectory(string path)
    {
        for (var directory = path; directory is not null; directory = Path.GetDirectoryName(directory))
            if (!HasAttributes(directory, true)) return false;
        return true;
    }

    private static bool IsLocalFile(string path) =>
        Path.GetDirectoryName(path) is { } parent && IsLocalDirectory(parent) && HasAttributes(path, false);

    private static bool HasAttributes(string path, bool directory)
    {
        try
        {
            const FileAttributes mask = WindowsStorage.SkippedAttributes | FileAttributes.Directory;
            return (File.GetAttributes(WindowsStorage.ExtendedPath(path)) & mask) ==
                (directory ? FileAttributes.Directory : 0);
        }
        catch (Exception ex) when (Attribution.IsPathError(ex) || ex is ArgumentException or NotSupportedException) { return false; }
    }

    private static bool HasDirectory(string root, string name) => HasAttributes(Path.Join(root, name), true);
    private static bool HasFile(string root, string name) => HasAttributes(Path.Join(root, name), false);

    private static string[] Children(string root, bool directories, string pattern = "*")
    {
        var options = new EnumerationOptions
        {
            AttributesToSkip = WindowsStorage.SkippedAttributes,
            IgnoreInaccessible = true
        };
        try
        {
            var entries = directories ? Directory.EnumerateDirectories(root, pattern, options) :
                Directory.EnumerateFiles(root, pattern, options);
            return entries.Take(ProbeLimit).ToArray();
        }
        catch (Exception ex) when (Attribution.IsPathError(ex)) { return []; }
    }

    private static bool IsAndroidSdk(string root) =>
        HasDirectory(root, "platform-tools") && HasFile(root, @"platform-tools\source.properties") ||
        HasDirectory(root, "platforms") && (HasDirectory(root, "build-tools") || HasDirectory(root, "system-images"));

    private static bool IsCargoTarget(string root) =>
        IsCargoProfile(Path.Join(root, "debug")) || IsCargoProfile(Path.Join(root, "release")) ||
        Children(root, true).Any(path => IsCargoProfile(path) ||
            IsCargoProfile(Path.Join(path, "debug")) || IsCargoProfile(Path.Join(path, "release")));

    private static bool IsCargoProfile(string path) => HasAttributes(path, true) &&
        HasDirectory(path, ".fingerprint") && HasDirectory(path, "deps");

    private static bool IsGradleCache(string path)
    {
        var name = Path.GetFileName(path);
        return name is "modules-2" or "jars-9" or "build-cache-1" ||
            name.Length > 0 && char.IsAsciiDigit(name[0]) && (HasDirectory(path, "fileHashes") || HasDirectory(path, "transforms"));
    }

    private static bool IsPnpmVersion(string path) => HasDirectory(path, "files") &&
        (HasDirectory(path, "index") || IsStoreVersion(Path.GetFileName(path)));

    private static bool IsStoreVersion(string name) =>
        name.Length > 1 && name[0] is 'v' or 'V' && name.AsSpan(1).IndexOfAnyExceptInRange('0', '9') == -1;

    private static bool IsUvCache(string name) =>
        name.StartsWith("archive-v", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("wheels-v", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("sdists-v", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("simple-v", StringComparison.OrdinalIgnoreCase);

    private static bool IsHubRepository(string name) =>
        name.StartsWith("models--", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("datasets--", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("spaces--", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("kernels--", StringComparison.OrdinalIgnoreCase);

    private static bool IsOllamaBlob(string name)
    {
        if (name.Length < BlobNameLength || !name.StartsWith(BlobPrefix, StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var character in name.AsSpan(BlobPrefix.Length, 64))
            if (!char.IsAsciiHexDigit(character)) return false;
        var suffix = name.AsSpan(BlobNameLength);
        return suffix.IsEmpty || suffix.Equals(PartialSuffix, StringComparison.OrdinalIgnoreCase) ||
            suffix.Length > PartialSuffix.Length + 1 && suffix.StartsWith("-partial-", StringComparison.OrdinalIgnoreCase) &&
            suffix[(PartialSuffix.Length + 1)..].IndexOfAnyExceptInRange('0', '9') == -1;
    }

    private static bool HasComfyModels(string root) =>
        HasDirectory(root, "checkpoints") && (HasDirectory(root, "loras") || HasDirectory(root, "vae")) ||
        HasDirectory(root, "diffusion_models") && HasDirectory(root, "text_encoders");

    private static bool IsModelExtension(ReadOnlySpan<char> extension) =>
        extension.Equals(".safetensors", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".ckpt", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".gguf", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".pt", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".pth", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".onnx", StringComparison.OrdinalIgnoreCase);
}
