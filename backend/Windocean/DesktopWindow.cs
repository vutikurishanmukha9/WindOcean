using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Windocean;

internal sealed class DesktopWindow : Form
{
    private readonly Uri origin;
    private readonly string access;
    private readonly string profile;
    private readonly WebView2 view;

    internal int ExitCode { get; private set; }

    internal DesktopWindow(Uri origin, string access, string dataDirectory)
    {
        this.origin = origin;
        this.access = access;
        profile = Path.Combine(dataDirectory, "WebView2");

        Text = "Windocean Clean";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        var workArea = Screen.PrimaryScreen?.WorkingArea.Size ?? new Size(1280, 800);
        MinimumSize = new Size(Math.Min(600, workArea.Width), Math.Min(480, workArea.Height));
        Size = new Size(Math.Min(1280, workArea.Width), Math.Min(840, workArea.Height));

        view = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(248, 247, 246),
        };
        Controls.Add(view);
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
            if (IsDisposed || Disposing) return;
            await view.EnsureCoreWebView2Async(environment);
            if (IsDisposed || Disposing) return;

            var browser = view.CoreWebView2;
            browser.Settings.AreBrowserAcceleratorKeysEnabled = false;
            browser.Settings.AreDefaultContextMenusEnabled = false;
            browser.Settings.AreDevToolsEnabled = false;
            browser.Settings.AreHostObjectsAllowed = false;
            browser.Settings.IsStatusBarEnabled = false;
            browser.Settings.IsWebMessageEnabled = false;

            browser.NavigationStarting += (_, navigation) => navigation.Cancel = !IsAppLocation(navigation.Uri);
            browser.NewWindowRequested += (_, requested) =>
            {
                requested.Handled = true;
                if (IsAppLocation(requested.Uri)) browser.Navigate(requested.Uri);
            };
            browser.NavigationCompleted += (_, navigation) =>
            {
                if (!navigation.IsSuccess && navigation.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                    BeginInvoke(() => Fail("The local workspace could not load. Close and reopen Windocean Clean."));
            };

            var cookie = browser.CookieManager.CreateCookie(LocalAgent.DesktopCookie, access, origin.Host, "/");
            cookie.IsHttpOnly = true;
            cookie.SameSite = CoreWebView2CookieSameSiteKind.Strict;
            browser.CookieManager.AddOrUpdateCookie(cookie);
            browser.Navigate(new Uri(origin, "/desktop#overview").AbsoluteUri);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Fail("The Microsoft Edge WebView2 Runtime is required. Install the Evergreen Runtime and reopen Windocean Clean.");
        }
        catch (Exception ex)
        {
            Fail($"The desktop workspace could not start.{Environment.NewLine}{Environment.NewLine}{ex.Message}");
        }
    }

    private bool IsAppLocation(string location) =>
        Uri.TryCreate(location, UriKind.Absolute, out var uri) && uri.GetLeftPart(UriPartial.Authority) == origin.GetLeftPart(UriPartial.Authority);

    private void Fail(string message)
    {
        if (IsDisposed || Disposing || ExitCode != 0) return;
        ExitCode = 1;
        MessageBox.Show(this, message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        Close();
    }
}
