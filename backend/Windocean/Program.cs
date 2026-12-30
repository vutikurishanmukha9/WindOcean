using System.Text.Json;
using System.Windows;

namespace Windocean;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length > 0 && args is not ["--scan-folder", _, "--report", _]) return 2;
            var isStoreBuild = DistributionChannel.IsMicrosoftStore;
            using var installerMutex = isStoreBuild ? null : new Mutex(false, "WindoceanClean.Running");
            var configuredDirectory = isStoreBuild ? null : Environment.GetEnvironmentVariable("WINDOCEAN_DATA_DIRECTORY");
            var appDataFolder = isStoreBuild ? "Windocean Clean Store" : "Windocean Clean";
            var dataDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(string.IsNullOrWhiteSpace(configuredDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), appDataFolder)
                : configuredDirectory));
            Directory.CreateDirectory(dataDirectory);
            using var instance = File.Open(Path.Combine(dataDirectory, "agent.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            var session = new StorageSession(dataDirectory, protectIndex: isStoreBuild);
            if (args is ["--scan-folder", var root, "--report", var output])
            {
                var scope = WindowsStorage.GetScope(root, dataDirectory);
                var scan = session.ScanAsync(scope, null, CancellationToken.None).GetAwaiter().GetResult();
                if (scan.Status != "completed") throw new IOException(scan.Message ?? scan.Status);
                session.WriteReport(output, scope.Root, includePaths: false);
                return 0;
            }
            return new Application().Run(new Dashboard(session));
        }
        catch (Exception ex)
        {
            if (args is ["--scan-folder", _, "--report", var output])
            {
                try { File.WriteAllText(output, JsonSerializer.Serialize(new { error = ex.Message })); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                return 1;
            }
            var message = ex is IOException { HResult: unchecked((int)0x80070020) }
                ? "Windocean Clean is already running. Switch to its existing window."
                : $"Windocean Clean could not start.\n\n{ex.Message}";
            MessageBox.Show(message, "Windocean Clean", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }
}
