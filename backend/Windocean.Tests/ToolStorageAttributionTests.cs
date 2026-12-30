using System.Text.Json;
using Microsoft.Data.Sqlite;
using Windocean;
using Xunit;

namespace Windocean.Tests;

public sealed class ToolStorageAttributionTests : IDisposable
{
    private readonly string temporary = Directory.CreateTempSubdirectory("windocean-tools-").FullName;

    [Fact]
    public void RulesUseTheMostSpecificExistingPathAndIgnoreUnsetVariables()
    {
        var profile = Folder(@"roaming\Opera Software\Opera Stable");
        var cache = Folder(@"local\Opera Software\Opera Stable\Default\Cache");
        var localBoth = Folder(@"roaming\Opera Software\Opera Stable\Default\Cache");
        var paths = new Dictionary<string, string> { ["APPDATA"] = Path.Join(temporary, "roaming"), ["PROFILE_NAME"] = "Opera Stable" };
        string? Lookup(string name) => paths.GetValueOrDefault(name);
        Assert.Equal(profile, ToolStorageAttribution.Expand(@"%APPDATA%\Opera Software\%PROFILE_NAME%", Lookup));
        Assert.Null(ToolStorageAttribution.Expand(@"%APPDATA%\%UNSET%\Cache", Lookup));
        Assert.Null(new Attribution(null, Lookup).ScopeOwner(cache));

        paths["LOCALAPPDATA"] = paths["APPDATA"];
        var attribution = new Attribution(null, Lookup);
        Assert.Equal("Profiles", attribution.ScopeOwner(profile)?.Component);
        var owner = attribution.ScopeOwner(localBoth);
        Assert.Equal("opera", owner?.ApplicationId);
        Assert.Equal("Cache", owner?.Component);
    }

    [Fact]
    public void EmbeddedRulesVerifyDefaultsAndRelocatedToolDirectories()
    {
        var user = Folder("user");
        var local = Folder("local");
        var roaming = Folder("roaming");
        var programData = Folder("program-data");
        var cargo = Folder(@"relocated-cargo\debug\.fingerprint");
        Folder(@"relocated-cargo\debug\deps");
        var sdk = Folder(@"relocated-sdk\platforms");
        Folder(@"relocated-sdk\build-tools");
        Write(@"relocated-avd\Pixel.avd\config.ini");
        var gradle = Folder(@"relocated-gradle\caches\modules-2");
        Folder(@"user\.gradle\wrapper\dists\gradle-9.0-bin");
        var pnpm = Folder(@"relocated-pnpm\v10\files");
        Folder(@"relocated-pnpm\v10\index");
        var volumeStore = Folder(@"workspace\node_modules\.pnpm-store\v3\files");
        Folder(@"local\pip\Cache\http-v2");
        Folder(@"relocated-uv\wheels-v5");
        Write(@"relocated-uv\CACHEDIR.TAG");
        Folder(@"local\NVIDIA\DXCache");
        Folder(@"program-data\NVIDIA Corporation\Downloader");
        Folder(@"relocated-hub\models--test--model\blobs");
        Folder(@"relocated-ollama\blobs");
        Folder(@"relocated-ollama\manifests");
        Write(@"user\.lmstudio\models\test\demo\demo.gguf");
        Write(@"relocated-lm\test\demo\demo.gguf");
        Write(@"user\.lmstudio\settings.json",
            JsonSerializer.Serialize(new { downloadsFolder = Path.Join(temporary, "relocated-lm") }));
        Folder(@"relocated-comfy\models\checkpoints");
        Folder(@"relocated-comfy\models\loras");
        Write(@"roaming\ComfyUI\config.json",
            JsonSerializer.Serialize(new { basePath = Path.Join(temporary, "relocated-comfy") }));
        Folder(@"unknown\wheels-old");

        var environment = new Dictionary<string, string>
        {
            ["USERPROFILE"] = user,
            ["LOCALAPPDATA"] = local,
            ["APPDATA"] = roaming,
            ["ProgramData"] = programData,
            ["CARGO_TARGET_DIR"] = Path.Join(temporary, "relocated-cargo"),
            ["ANDROID_HOME"] = Path.Join(temporary, "relocated-sdk"),
            ["ANDROID_AVD_HOME"] = Path.Join(temporary, "relocated-avd"),
            ["GRADLE_USER_HOME"] = Path.Join(temporary, "relocated-gradle"),
            ["npm_config_store_dir"] = Path.Join(temporary, "relocated-pnpm"),
            ["PIP_CACHE_DIR"] = Path.Join(temporary, "unknown"),
            ["UV_CACHE_DIR"] = Path.Join(temporary, "relocated-uv"),
            ["HF_HUB_CACHE"] = Path.Join(temporary, "relocated-hub"),
            ["OLLAMA_MODELS"] = Path.Join(temporary, "relocated-ollama")
        };
        var attribution = new Attribution(null, key => environment.GetValueOrDefault(key));

        AssertOwner(cargo, "cargo", "Build outputs", "Medium");
        AssertOwner(sdk, "android-sdk", "SDK components", "Medium");
        AssertOwner(Path.Join(temporary, @"relocated-avd\Pixel.avd"), "android-sdk", "Virtual devices and data", "Medium");
        AssertOwner(gradle, "gradle", "Build and dependency cache", "Medium");
        AssertOwner(Path.Join(user, @".gradle\wrapper\dists"), "gradle", "Distribution downloads", "High");
        AssertOwner(pnpm, "pnpm", "Package store cache", "Medium");
        AssertOwner(volumeStore, "pnpm", "Package store cache", "Medium");
        AssertOwner(Path.Join(local, @"pip\Cache"), "pip", "Package download cache", "High");
        AssertOwner(Path.Join(temporary, "relocated-uv"), "uv", "Package download cache", "Medium");
        AssertOwner(Path.Join(local, @"NVIDIA\DXCache"), "nvidia", "Shader cache", "Medium");
        AssertOwner(Path.Join(programData, @"NVIDIA Corporation\Downloader"), "nvidia", "Driver downloads", "Medium");
        AssertOwner(Path.Join(temporary, @"relocated-hub\models--test--model"), "hf", "Hub download cache", "Medium");
        AssertOwner(Path.Join(temporary, @"relocated-ollama\blobs"), "ollama", "Model library data", "Medium");
        AssertOwner(Path.Join(user, @".lmstudio\models\test\demo"), "lmstudio", "Model library data", "High");
        AssertOwner(Path.Join(temporary, "relocated-lm"), "lmstudio", "Model library data", "Medium");
        AssertOwner(Path.Join(temporary, @"relocated-comfy\models"), "comfyui", "Model library data", "Medium");
        Assert.Null(attribution.ScopeOwner(Path.Join(temporary, "unknown")));

        void AssertOwner(string path, string app, string component, string confidence)
        {
            var owner = Assert.IsType<Ownership>(attribution.ScopeOwner(path));
            Assert.Equal(app, owner.ApplicationId);
            Assert.Equal(component, owner.Component);
            Assert.Equal(confidence, owner.Confidence);
        }
    }

    [Fact]
    public async Task ScanPersistsDistinctComponentsAndCountsOverlapsOnlyOnce()
    {
        const string digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var scanRoot = Folder("fixture");
        var hub = Folder(@"fixture\hub\models--test--example\blobs");
        var shared = Folder(@"fixture\shared");
        var ollama = Folder(@"fixture\ollama\blobs");
        Folder(@"fixture\ollama\manifests");
        Folder(@"fixture\shared\http-v2");
        Folder(@"fixture\shared\wheels-v5");
        Write(@"fixture\shared\CACHEDIR.TAG");
        Write(@"fixture\shared\common.bin", new string('s', 3400));
        Write($@"fixture\hub\models--test--example\blobs\{digest}.incomplete", new string('h', 5500));
        Write($@"fixture\hub\models--test--example\blobs\{digest}", new string('h', 5500));
        Write($@"fixture\ollama\blobs\sha256-{digest}-partial-0", new string('o', 4400));
        Write($@"fixture\ollama\blobs\sha256-{digest}", new string('o', 7200));
        Write(@"fixture\ollama\blobs\other-partial", new string('x', 3100));
        Write(@"fixture\CargoProject\Cargo.toml");
        Folder(@"fixture\CargoProject\target\debug\.fingerprint");
        Write(@"fixture\CargoProject\target\debug\deps\built.exe", new string('r', 8000));
        Write(@"fixture\ordinary\target\unknown.gguf", new string('u', 6800));

        var rules = Folder("rules");
        AppRule[] definitions =
        [
            new("cargo", "Cargo", "Rust Project", [], []),
            new("hf", "Hugging Face Hub", "Hugging Face", [], [new(Path.GetDirectoryName(Path.GetDirectoryName(hub))!, "Hub download cache", "hf-hub")]),
            new("ollama", "Ollama", "Ollama", [], [new(Path.GetDirectoryName(ollama)!, "Model library data", "ollama-models")]),
            new("pip", "pip", "Fixture", [], [new(shared, "Package download cache", "pip-cache")]),
            new("uv", "uv", "Fixture", [], [new(shared, "Package download cache", "uv-cache")])
        ];
        Write(@"rules\fixture.json", JsonSerializer.Serialize(definitions));

        var updated = await Scan(scanRoot, rules);
        var store = updated.Store;
        var scan = updated.Scan;
        var files = store.Files(scan.Id, "all", 100, 0);
        var unknown = Assert.Single(files, file => file.Name == "unknown.gguf");
        Assert.Null(unknown.ApplicationId);
        Assert.Equal(6800, unknown.LogicalBytes);
        Assert.Equal(Path.Join(scanRoot, @"ordinary\target\unknown.gguf"), unknown.Path);
        Assert.True(unknown.AllocatedBytes > 0);

        var overlap = Assert.Single(files, file => file.Name == "common.bin");
        Assert.Equal("Shared files", overlap.Category);
        Assert.Equal("Ambiguous", overlap.Confidence);
        Assert.Null(overlap.ApplicationId);
        Assert.True(overlap.AllocatedBytes > 0);
        Assert.Equal(scan.AllocatedBytes, files.Sum(file => file.AllocatedBytes));

        var owners = store.Applications(scan.Id, 100, measuredOnly: true);
        Assert.Equal(new[] { "cargo", "hf", "ollama" }, owners.Select(x => x.Id).Order());
        Assert.Equal(files.Where(file => file.ApplicationId is not null).Sum(file => file.AllocatedBytes),
            owners.Sum(application => application.AllocatedBytes));
        Assert.Equal(new[] { "hf", "ollama" }, store.Applications(scan.Id, 100, query: "incomplete downloads",
            measuredOnly: true).Select(x => x.Id).Order());

        var hf = Assert.IsType<AppDetails>(store.Application(scan.Id, "hf"));
        Assert.Equal(2, hf.Components.Count);
        Assert.Equal("Incomplete AI downloads", Assert.Single(hf.Entries, file => file.Component == "Incomplete downloads").Category);
        Assert.Equal("AI download cache", Assert.Single(hf.Entries, file => file.Component == "Hub download cache").Category);
        var ollamaDetails = Assert.IsType<AppDetails>(store.Application(scan.Id, "ollama"));
        Assert.Equal("Model library", Assert.Single(ollamaDetails.Entries, file => file.Name == $"sha256-{digest}").Component);
        Assert.Equal("Model library data", Assert.Single(ollamaDetails.Entries, file => file.Name == "other-partial").Component);
        Assert.Equal($"sha256-{digest}-partial-0", Assert.Single(ollamaDetails.Entries, file => file.Component == "Incomplete downloads").Name);

        var subtree = await Scan(Path.Join(scanRoot, @"CargoProject\target\debug\deps"), rules);
        Assert.Equal("cargo", Assert.Single(subtree.Store.Applications(subtree.Scan.Id, 10, measuredOnly: true)).Id);
    }

    private async Task<(ScanStore Store, ScanStatus Scan)> Scan(string root, string rules)
    {
        var store = new ScanStore(Path.Join(temporary, Guid.NewGuid().ToString("N") + ".sqlite"));
        var scan = new ScanStatus(Guid.NewGuid().ToString("N"), root, "running",
            DateTimeOffset.UtcNow.ToString("O"), null, 0, 0, 0, 0, 0, null);
        var drive = new DriveSummary(root, "Fixture", "NTFS", 100_000_000, 50_000_000);
        store.Create(scan, drive);
        scan = await new DriveScanner(store, rules, "").RunAsync(scan, _ => { }, CancellationToken.None);
        scan = scan with { Status = "completed", FinishedAt = DateTimeOffset.UtcNow.ToString("O") };
        store.Finish(scan, drive);
        return (store, scan);
    }

    private string Folder(string relative) => Directory.CreateDirectory(Path.Join(temporary, relative)).FullName;

    private void Write(string relative, string content = "fixture")
    {
        var path = Path.Join(temporary, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(temporary, recursive: true);
    }
}
