using System.ComponentModel;
using System.Diagnostics;

namespace Windocean;

internal static class ReleaseUpdates
{
    private const string StoreProductId = "9PCLKHZ3RQBS";
    private static readonly Uri StoreApp = new($"ms-windows-store://pdp/?ProductId={StoreProductId}");
    private static readonly Uri StoreWeb = new($"https://apps.microsoft.com/detail/{StoreProductId}");

    internal static Version InstalledVersion { get; } = typeof(ReleaseUpdates).Assembly.GetName().Version!;

    internal static bool OpenMicrosoftStore(Action<Uri>? launch = null)
    {
        launch ??= Launch;
        return TryLaunch(StoreApp, launch) || TryLaunch(StoreWeb, launch);
    }

    private static bool TryLaunch(Uri uri, Action<Uri> launch)
    {
        try
        {
            launch(uri);
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Trace.TraceWarning("Could not open the Microsoft Store listing via {0}: {1}", uri.Scheme, ex.Message);
            return false;
        }
    }

    private static void Launch(Uri uri)
    {
        using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }
}
