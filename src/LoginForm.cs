using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace RbxMultiInstance;

/// <summary>
/// Shows the real roblox.com login page in Edge WebView2 (built into Windows).
/// You type your password into Roblox's own page - this app never sees it.
/// Once Roblox sets the login cookie, we read it, close the window and delete the
/// temporary browser profile.
/// </summary>
internal sealed class LoginForm : Form
{
    private static readonly string TempRoot =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RbxMultiInstance");

    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly string _profileDir = Path.Combine(TempRoot, "login-" + Guid.NewGuid().ToString("N"));
    private readonly System.Windows.Forms.Timer _poll = new() { Interval = 1000 };
    private bool _checking, _done;

    public string? Cookie { get; private set; }
    public RobloxUser? User { get; private set; }

    public LoginForm()
    {
        Text = "Log in to Roblox";
        Icon = AppInfo.Icon;
        ClientSize = new Size(500, 720);
        StartPosition = FormStartPosition.CenterParent;
        Controls.Add(_web);

        Load += async (_, _) =>
        {
            try { await InitAsync(); }
            catch (Exception ex)
            {
                // Closing the window while the browser is still starting cancels the startup.
                // That's expected - just don't crash.
                if (IsDisposed || Disposing || !Visible) return;
                MessageBox.Show(this, "The login page couldn't load:\n" + ex.Message, "Log in",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
            }
        };
        _poll.Tick += async (_, _) => await CheckLoginAsync();
    }

    private async Task InitAsync()
    {
        try
        {
            // A fresh, empty profile each time, so every account gets its own separate login.
            var env = await CoreWebView2Environment.CreateAsync(null, _profileDir);
            await _web.EnsureCoreWebView2Async(env);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            MessageBox.Show(this, "Microsoft Edge WebView2 Runtime is missing. Install it from\nhttps://developer.microsoft.com/microsoft-edge/webview2/",
                "Log in", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
            return;
        }

        if (IsDisposed || _web.CoreWebView2 == null) return; // window was closed while starting
        var core = _web.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;

        // Keep this window on roblox.com. Anything else opens in your normal browser instead.
        core.NavigationStarting += (_, e) =>
        {
            if (!IsRobloxUrl(e.Uri))
            {
                e.Cancel = true;
                OpenInBrowser(e.Uri);
            }
        };
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (IsRobloxUrl(e.Uri)) core.Navigate(e.Uri); else OpenInBrowser(e.Uri);
        };

        core.Navigate("https://www.roblox.com/login");
        _poll.Start();
    }

    private async Task CheckLoginAsync()
    {
        if (_checking || _done || _web.CoreWebView2 == null) return;
        _checking = true;
        try
        {
            var cookies = await _web.CoreWebView2.CookieManager.GetCookiesAsync("https://www.roblox.com");
            string? value = cookies.FirstOrDefault(c => c.Name == ".ROBLOSECURITY")?.Value;
            if (string.IsNullOrEmpty(value)) return;

            var user = await RobloxApi.GetUserAsync(value);
            if (user == null) return; // not fully logged in yet (e.g. still on 2-step verification)

            _done = true;
            Cookie = value;
            User = user;
            DialogResult = DialogResult.OK;
            Close();
        }
        catch { /* network hiccup - try again on the next tick */ }
        finally { _checking = false; }
    }

    private static bool IsRobloxUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) &&
        (u.Scheme == "https" || u.Scheme == "about") &&
        (u.Scheme == "about" || u.Host == "roblox.com" || u.Host.EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase));

    private static void OpenInBrowser(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == "https" || u.Scheme == "http"))
            try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); } catch { }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _poll.Stop();
        _poll.Dispose();
        _web.Dispose();
        base.OnFormClosed(e);
        DeleteProfileLater(_profileDir);
    }

    // The browser engine needs a moment to exit before its folder can be deleted.
    private static void DeleteProfileLater(string dir) => Task.Run(async () =>
    {
        for (int i = 0; i < 10 && Directory.Exists(dir); i++)
        {
            try { Directory.Delete(dir, recursive: true); } catch { await Task.Delay(1000); }
        }
    });

    /// <summary>Removes temporary login profiles left over if the app was closed suddenly.</summary>
    public static void CleanupLeftoverProfiles()
    {
        if (!Directory.Exists(TempRoot)) return;
        foreach (string dir in Directory.GetDirectories(TempRoot, "login-*"))
            try { Directory.Delete(dir, recursive: true); } catch { }
    }
}
