using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;

namespace RbxMultiInstance;

internal sealed record RobloxUser(long Id, string Name, string DisplayName);

/// <summary>
/// The only network code in the app. It talks to exactly two Roblox servers:
///   users.roblox.com  - check a login is valid and get the username
///   auth.roblox.com   - get a one-time launch ticket (same as clicking Play on the website)
/// The cookie is sent only to these https://*.roblox.com addresses.
/// </summary>
internal static class RobloxApi
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        UseCookies = false,        // we add the cookie by hand, only to the requests below
        AllowAutoRedirect = false, // never follow a redirect somewhere else with the cookie
    })
    { Timeout = TimeSpan.FromSeconds(20) };

    private static HttpRequestMessage Request(HttpMethod method, string url, string cookie)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("Cookie", ".ROBLOSECURITY=" + cookie);
        return req;
    }

    /// <summary>Returns the logged-in user, or null if the cookie is invalid/expired.</summary>
    public static async Task<RobloxUser?> GetUserAsync(string cookie)
    {
        using var req = Request(HttpMethod.Get, "https://users.roblox.com/v1/users/authenticated", cookie);
        using var res = await Http.SendAsync(req);
        if (!res.IsSuccessStatusCode) return null;
        return await res.Content.ReadFromJsonAsync<RobloxUser>();
    }

    /// <summary>
    /// Gets a one-time authentication ticket for launching the Roblox client.
    /// Same flow as Roblox Account Manager (Account.GetAuthTicket): the first POST returns 403 with
    /// a CSRF token, the second POST with that token returns the ticket in a response header.
    /// </summary>
    public static async Task<string> GetAuthTicketAsync(string cookie, long placeId)
    {
        string? csrf = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var req = Request(HttpMethod.Post, "https://auth.roblox.com/v1/authentication-ticket/", cookie);
            req.Headers.Referrer = new Uri($"https://www.roblox.com/games/{placeId}/");
            if (csrf != null) req.Headers.Add("X-CSRF-TOKEN", csrf);
            req.Content = new StringContent("", Encoding.UTF8, "application/json");

            using var res = await Http.SendAsync(req);

            if (res.Headers.TryGetValues("rbx-authentication-ticket", out var ticket))
                return ticket.First();

            if (res.StatusCode == HttpStatusCode.Forbidden && res.Headers.TryGetValues("x-csrf-token", out var token))
            {
                csrf = token.First();
                continue;
            }

            if (res.StatusCode == HttpStatusCode.Unauthorized)
                throw new InvalidOperationException("this login has expired. Remove the account and add it again.");

            throw new InvalidOperationException($"Roblox answered {(int)res.StatusCode} {res.StatusCode}.");
        }
        throw new InvalidOperationException("Roblox didn't return a launch ticket.");
    }

    /// <summary>Opens the official Roblox client into the game, exactly like the website's Play button.</summary>
    /// <remarks>
    /// Same link format as evanovar/RobloxAccountManager (maintained, 2026). Note: no
    /// "+channel:+LaunchExp:InApp" - that flag starts the client in "in-app" mode, which uses
    /// Roblox's shared account switcher and makes every window switch to the same account
    /// (error 276).
    /// </remarks>
    public static void LaunchGame(string ticket, long placeId, Guid? jobId)
    {
        // The ticket goes inside a URL handed to Windows; refuse anything that could break out of it.
        if (ticket.Length == 0 || ticket.Any(c => char.IsWhiteSpace(c) || c is '+' or '"' or '<' or '>' or '&'))
            throw new InvalidOperationException("Roblox returned an unexpected ticket.");

        long tracker = Random.Shared.NextInt64(1_000_000_000_000_000, 9_000_000_000_000_000);
        long launchTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // placeId is a number and jobId a parsed Guid, so nothing here can inject extra parameters.
        string uri =
            $"roblox-player:1+launchmode:play+gameinfo:{ticket}+launchtime:{launchTime}" +
            "+placelauncherurl:https://assetgame.roblox.com/game/PlaceLauncher.ashx?request=RequestGameJob" +
            $"&browserTrackerId={tracker}&placeId={placeId}&isPlayTogetherGame=false" +
            (jobId is null ? "" : "&gameId=" + jobId.Value.ToString("D")) +
            $"+browsertrackerid:{tracker}+robloxLocale:en_us+gameLocale:en_us";

        Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
    }

    /// <summary>Handles of the Roblox client windows open right now.</summary>
    public static HashSet<IntPtr> RobloxWindows() => RobloxWindowFinder.Find();

    /// <summary>
    /// Waits until a NEW Roblox window (not in <paramref name="before"/>) appears, then a little
    /// longer so the client can finish logging in before the next one starts.
    /// Uses the Windows window list only - never opens or touches the Roblox process.
    /// </summary>
    public static async Task<bool> WaitForNewClientAsync(HashSet<IntPtr> before, TimeSpan timeout, TimeSpan settle)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (RobloxWindowFinder.Find().Any(h => !before.Contains(h)))
            {
                await Task.Delay(settle);
                return true;
            }
            await Task.Delay(500);
        }
        return false;
    }
}
