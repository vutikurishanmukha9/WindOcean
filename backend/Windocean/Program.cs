using System.Security.Cryptography;

namespace Windocean;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var headless = args.Contains("--headless", StringComparer.Ordinal);
        try
        {
            var dataDirectory = Path.GetFullPath(Environment.GetEnvironmentVariable("WINDOCEAN_DATA_DIRECTORY")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Windocean Clean"));
            Directory.CreateDirectory(dataDirectory);

            // A second instance must not reset the active scan or write to the same index.
            using var instance = File.Open(Path.Combine(dataDirectory, "agent.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (headless)
            {
                LocalAgent.Create(dataDirectory, desktopAccess: null).Run();
                return 0;
            }

            ApplicationConfiguration.Initialize();
            return RunDesktop(dataDirectory);
        }
        catch (Exception ex)
        {
            if (headless)
            {
                Console.Error.WriteLine(ex);
            }
            else
            {
                var message = ex is IOException { HResult: unchecked((int)0x80070020) }
                    ? "Windocean Clean is already running. Switch to its existing window."
                    : $"Windocean Clean could not start.{Environment.NewLine}{Environment.NewLine}{ex.Message}";
                MessageBox.Show(message, "Windocean Clean", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            return 1;
        }
    }

    private static int RunDesktop(string dataDirectory)
    {
        var access = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var app = LocalAgent.Create(dataDirectory, access);
        try
        {
            app.StartAsync().GetAwaiter().GetResult();
            var origin = new Uri(app.Urls.Single(), UriKind.Absolute);
            using var window = new DesktopWindow(origin, access, dataDirectory);
            Application.Run(window);
            return window.ExitCode;
        }
        finally
        {
            try { app.StopAsync().GetAwaiter().GetResult(); }
            finally { app.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        }
    }
}
