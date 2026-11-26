using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace RbxMultiInstance;

/// <summary>
/// Main window. The interface is an HTML page (ui/index.html, built into the .exe) shown in
/// Edge WebView2. The page and this class talk through small JSON messages.
///
/// SECURITY: login cookies stay on this side. The page only ever receives id, username,
/// display name, alias and description. The page can't load anything from the internet (CSP).
/// </summary>
internal sealed class MainForm : Form
{
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(14, 15, 19) };
    private readonly SingletonLock _lock = new();
    private readonly System.Windows.Forms.Timer _fileRetry = new() { Interval = 5000 };
    private string? _multiProblem; // why multi-instance couldn't turn on at startup
    private AppData? _data;          // null while the app is locked
    private PasswordKey? _password;  // set when the app has a password
    private string? _startupWarning;
    private bool _busy;

    public MainForm()
    {
        Text = AppInfo.Name;
        ClientSize = new Size(940, 560);
        MinimumSize = new Size(760, 480);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(14, 15, 19);
        Icon = AppInfo.Icon;
        Controls.Add(_web);

        // With an app password, nothing is loaded until the user unlocks it in the UI.
        if (!AccountStore.IsPasswordProtected)
            OnUnlocked(AccountStore.Load(out _startupWarning), null);

        // Keep trying to protect Roblox's shared login files while another client has them open.
        _fileRetry.Tick += (_, _) =>
        {
            if (!_lock.IsHeld || _lock.PendingFiles.Count == 0) return;
            _lock.RetryPendingFiles();
            if (_lock.PendingFiles.Count == 0)
                Status("Roblox's login file is protected now. Accounts won't switch each other anymore.", "ok");
        };
        _fileRetry.Start();

        Load += async (_, _) => await InitWebAsync();
    }

    private async Task InitWebAsync()
    {
        string profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RbxMultiInstance", "ui");
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, profile);
            await _web.EnsureCoreWebView2Async(env);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            MessageBox.Show(this, "Microsoft Edge WebView2 Runtime is missing. Install it from\nhttps://developer.microsoft.com/microsoft-edge/webview2/",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
            return;
        }

        var core = _web.CoreWebView2;
#if !DEBUG
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
#endif
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;

        // The page must never navigate anywhere. Links don't open new windows either.
        core.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith("data:", StringComparison.Ordinal) && e.Uri != "about:blank") e.Cancel = true; };
        core.NewWindowRequested += (_, e) => e.Handled = true;
        // WebView2 forbids opening dialogs (like the login window) from inside its own event
        // handler - the second WebView2 never starts and stays white. So we only queue the
        // message here and handle it after the event has returned.
        core.WebMessageReceived += (_, e) =>
        {
            string json = e.WebMessageAsJson;
            BeginInvoke(new Action(async () =>
            {
                try { await OnMessageAsync(json); }
                catch (Exception ex) { Status("Something went wrong: " + ex.Message, "error"); }
            }));
        };

        core.NavigateToString(LoadEmbeddedHtml());
    }

    private static string LoadEmbeddedHtml()
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream("RbxMultiInstance.ui.index.html")
            ?? throw new InvalidOperationException("UI resource missing from build.");
        using var reader = new StreamReader(stream);
        string html = reader.ReadToEnd();

        // The logo (src/assets/logo.png) is put into the page as a data: URL, since the page can't load files.
        using var logo = asm.GetManifestResourceStream("RbxMultiInstance.assets.logo.png");
        string logoUrl = "";
        if (logo != null)
        {
            using var ms = new MemoryStream();
            logo.CopyTo(ms);
            logoUrl = "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
        }
        return html.Replace("{{APP_NAME}}", AppInfo.Name).Replace("{{LOGO}}", logoUrl);
    }

    // ---------- messages from the page ----------

    private async Task OnMessageAsync(string json)
    {
        JsonNode? msg;
        try { msg = JsonNode.Parse(json); } catch { return; }
        string? type = msg?["type"]?.GetValue<string>();

        // While locked, only these messages are allowed.
        if (_data == null)
        {
            switch (type)
            {
                case "ready": Send(new { type = "locked" }); break;
                case "unlock": await UnlockAsync(msg!["password"]?.GetValue<string>() ?? ""); break;
                case "forgot": ForgotPassword(); break;
            }
            return;
        }

        switch (type)
        {
            case "ready":
                SendState();
                ReportMultiStatus(quietIfOk: true);
                ShowStartupWarning();
                break;

            case "setPassword":
                await SetPasswordAsync(msg!["password"]?.GetValue<string>() ?? "");
                break;

            case "add":
                AddAccount();
                break;

            case "remove":
                RemoveAccounts(ReadIds(msg));
                break;

            case "update":
                UpdateAccount(msg!["id"]?.GetValue<long>() ?? 0,
                              Clip(msg["alias"]?.GetValue<string>(), 50),
                              Clip(msg["description"]?.GetValue<string>(), 500));
                break;

            case "setMulti":
                SetMulti(msg!["on"]?.GetValue<bool>() ?? false);
                break;

            case "join":
                await JoinAsync(ReadIds(msg), msg!["placeId"]?.GetValue<string>() ?? "", msg["jobId"]?.GetValue<string>() ?? "");
                break;
        }
    }

    // ---------- app password ----------

    private void OnUnlocked(AppData data, PasswordKey? key)
    {
        _data = data;
        _password = key;
        if (_data.MultiInstance) _lock.TryAcquire(out _multiProblem);
    }

    /// <summary>Tells the user if multi-instance is off because of Roblox, or only partly protected.</summary>
    private void ReportMultiStatus(bool quietIfOk)
    {
        if (_multiProblem != null)
        {
            Status(_multiProblem, "error");
            _multiProblem = null;
        }
        else if (_lock.IsHeld && _lock.PendingFiles.Count > 0)
        {
            Status("Multi-instance is on. Roblox's login file is in use by another Roblox client " +
                   "(for example in another RDP session), so accounts launched here may switch each other " +
                   "until it closes. Retrying automatically…", "info");
        }
        else if (!quietIfOk && _lock.IsHeld)
        {
            Status("Multi-instance is on.", "ok");
        }
    }

    private void ShowStartupWarning()
    {
        if (_startupWarning == null) return;
        string w = _startupWarning;
        _startupWarning = null;
        MessageBox.Show(this, w, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private async Task UnlockAsync(string password)
    {
        PasswordKey? key = null; AppData? data = null; string? warning = null;
        bool ok = password.Length > 0 &&
                  await Task.Run(() => AccountStore.TryUnlock(password, out key, out data, out warning));
        if (!ok)
        {
            await Task.Delay(700); // slow down guessing
            Send(new { type = "unlockFailed" });
            return;
        }
        _startupWarning = warning;
        OnUnlocked(data!, key);
        SendState();
        ReportMultiStatus(quietIfOk: true);
        ShowStartupWarning();
    }

    private void ForgotPassword()
    {
        if (MessageBox.Show(this,
                "There's no way to recover a forgotten password - that's what keeps your accounts safe.\n\n" +
                "Reset the app? Your saved accounts will be removed from the app and you'll need to add them again.",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        string aside = AccountStore.MoveAside();
        OnUnlocked(new AppData(), null);
        SendState();
        Status("App reset. The old locked file was kept as " + Path.GetFileName(aside) + ".", "info");
    }

    private async Task SetPasswordAsync(string password)
    {
        if (password.Length == 0)
        {
            _password = null;
            Save();
            SendState();
            Status("Password removed. The app opens without a password now.", "ok");
            return;
        }
        if (password.Length < 4) { Status("Use at least 4 characters.", "error"); return; }

        _password = await Task.Run(() => AccountStore.NewKey(password));
        Save();
        SendState();
        Status("Password set. You'll need it every time you open the app.", "ok");
    }

    private static List<long> ReadIds(JsonNode? msg) =>
        msg?["ids"]?.AsArray().Select(n => n?.GetValue<long>() ?? 0).Where(id => id > 0).ToList() ?? new();

    private static string Clip(string? s, int max)
    {
        string t = (s ?? "").Trim();
        return t.Length > max ? t[..max] : t;
    }

    private void AddAccount()
    {
        using var login = new LoginForm();
        if (login.ShowDialog(this) != DialogResult.OK || login.Cookie == null || login.User == null) return;

        var existing = _data!.Accounts.FirstOrDefault(a => a.UserId == login.User.Id);
        if (existing != null)
        {
            existing.Cookie = login.Cookie;
            existing.Username = login.User.Name;
            existing.DisplayName = login.User.DisplayName;
            Status($"Refreshed login for {existing.Username}.", "ok");
        }
        else
        {
            _data!.Accounts.Add(new Account
            {
                UserId = login.User.Id,
                Username = login.User.Name,
                DisplayName = login.User.DisplayName,
                Cookie = login.Cookie,
            });
            Status($"Added {login.User.Name}.", "ok");
        }
        Save();
        SendState();
    }

    private void RemoveAccounts(List<long> ids)
    {
        if (ids.Count == 0) return;
        string names = string.Join(", ", _data!.Accounts.Where(a => ids.Contains(a.UserId)).Select(a => a.Username));
        if (MessageBox.Show(this, $"Remove {names}?\n\nThe saved login is deleted from this PC.", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        _data!.Accounts.RemoveAll(a => ids.Contains(a.UserId));
        Save();
        SendState();
        Status("Removed.", "ok");
    }

    private void UpdateAccount(long id, string alias, string description)
    {
        var acc = _data!.Accounts.FirstOrDefault(a => a.UserId == id);
        if (acc == null) return;
        acc.Alias = alias;
        acc.Description = description;
        Save();
        SendState();
        Status("Saved.", "ok");
    }

    private void SetMulti(bool on)
    {
        _data!.MultiInstance = on;
        if (on)
        {
            _lock.TryAcquire(out _multiProblem);
            ReportMultiStatus(quietIfOk: false);
        }
        else
        {
            _lock.Release();
            Status("Multi-instance is off. Roblox allows one window again.", "ok");
        }
        Save();
        SendState();
    }

    private async Task JoinAsync(List<long> ids, string placeText, string jobText)
    {
        if (_busy) return;

        if (!long.TryParse(placeText.Trim(), out long placeId) || placeId <= 0)
        { Status("Enter a valid Place ID (numbers only).", "error"); return; }

        Guid? jobId = null;
        if (!string.IsNullOrWhiteSpace(jobText))
        {
            if (!Guid.TryParse(jobText.Trim(), out var g)) { Status("Job ID doesn't look right. Leave it empty to join any server.", "error"); return; }
            jobId = g;
        }

        var accounts = _data!.Accounts.Where(a => ids.Contains(a.UserId)).ToList();
        if (accounts.Count == 0) { Status("Select at least one account.", "error"); return; }
        if (accounts.Count > 1 && !_lock.IsHeld)
        { Status("Turn on multi-instance to launch more than one account.", "error"); return; }

        _data!.PlaceId = placeId.ToString();
        _data!.JobId = jobId?.ToString("D") ?? "";
        Save();

        _busy = true;
        Send(new { type = "busy", on = true });
        int ok = 0;
        try
        {
            for (int i = 0; i < accounts.Count; i++)
            {
                var acc = accounts[i];
                Status($"Launching {acc.Username} ({i + 1}/{accounts.Count})…", "info");
                bool launched = false;
                var before = RobloxApi.RobloxWindows();
                try
                {
                    string ticket = await RobloxApi.GetAuthTicketAsync(acc.Cookie, placeId);
                    RobloxApi.LaunchGame(ticket, placeId, jobId);
                    launched = true;
                    ok++;
                }
                catch (Exception ex)
                {
                    Status($"{acc.Username}: {ex.Message}", "error");
                    await Task.Delay(2500);
                }

                // Wait until this client's window is open (and it has had time to log in)
                // before starting the next account, so they don't overlap.
                if (launched && i < accounts.Count - 1)
                {
                    Status($"Waiting for {acc.Username}'s window before the next account…", "info");
                    if (!await RobloxApi.WaitForNewClientAsync(before, TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(8)))
                        Status($"{acc.Username}'s window wasn't detected within 45 s - continuing anyway.", "error");
                }
            }
        }
        finally
        {
            _busy = false;
            Send(new { type = "busy", on = false });
        }
        if (ok > 0) Status($"Launched {ok} of {accounts.Count}.", ok == accounts.Count ? "ok" : "error");
    }

    // ---------- messages to the page ----------

    private void SendState() => Send(new
    {
        type = "state",
        hasPassword = _password != null,
        accounts = _data!.Accounts.Select(a => new // no cookie here, on purpose
        {
            id = a.UserId,
            username = a.Username,
            displayName = a.DisplayName,
            alias = a.Alias,
            description = a.Description,
        }),
        placeId = _data!.PlaceId,
        jobId = _data!.JobId,
        multi = _lock.IsHeld,
    });

    private void Status(string text, string kind) => Send(new { type = "status", text, kind });

    private void Send(object message)
    {
        if (_web.CoreWebView2 != null)
            _web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
    }

    private void Save()
    {
        if (_data == null) return;
        try { AccountStore.Save(_data, _password); }
        catch (Exception ex) { Status("Couldn't save: " + ex.Message, "error"); }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        Save();
        _fileRetry.Stop();
        _fileRetry.Dispose();
        _lock.Release();
        if (_password != null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(_password.Key);
        _web.Dispose();
        base.OnFormClosed(e);
    }
}
