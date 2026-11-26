<p align="center"><img src="src/assets/logo.png" width="96" alt="DevRealm logo"></p>

# DevRealm RbxMultiInstance

A small, open-source Roblox launcher for Windows:

- **Multi-instance.** Run several Roblox clients at once.
- **Account list.** Log in once per account, then launch any of them (or all at once) into a game with one click.

Lots of "account managers" you can download are malware built to steal your login. This one is a few hundred lines you can read yourself, and every release is built by GitHub Actions straight from this source.

## Where the code is

| File | What it does |
|---|---|
| `src/SingletonLock.cs` | Multi-instance: holds Roblox's `ROBLOX_singletonMutex` / `ROBLOX_singletonEvent` so more clients can start. |
| `src/LoginForm.cs` | Shows the real roblox.com login page and picks up the login cookie when you're logged in. |
| `src/AccountStore.cs` | Saves your accounts, encrypted. |
| `src/RobloxApi.cs` | The **only** network code. Talks to `users.roblox.com` and `auth.roblox.com`, nothing else. |
| `src/MainForm.cs` | The window; passes messages between the UI page and the code above. |
| `src/ui/index.html` | The interface (HTML/CSS). |

## How it works

**Multi-instance.** Roblox refuses to start a second client if a named mutex/event already exists. This app creates those names before Roblox does. It's the same method Roblox Account Manager uses (`UpdateMultiRoblox`). Roblox has said multi-client methods that don't modify the client binary aren't affected by its modified-client detection. This app never touches the Roblox client.

**Adding an account.** A window opens with the real `roblox.com/login` page (Microsoft Edge WebView2, built into Windows). You type your password into Roblox's page; the app never sees it. Once you're logged in, the app reads the `.ROBLOSECURITY` login cookie, closes the window and deletes that temporary browser profile. The window can't navigate away from roblox.com.

**Launching.** For each selected account, the app asks `auth.roblox.com` for a one-time launch ticket and opens the official Roblox client with it. It's the same thing the website's **Play** button does, and the same flow Roblox Account Manager uses.

## Your data

- Saved to `%APPDATA%\RbxMultiInstance\accounts.dat`, **encrypted with Windows DPAPI**. Only your Windows user on this PC can decrypt it; a copy on another PC is useless.
- The login cookie is sent **only** to `https://users.roblox.com` and `https://auth.roblox.com`. There's no telemetry, no update checks and no other servers.
- The interface page never receives cookies, and its Content Security Policy blocks it from loading anything from the internet.
- **Never send anyone your `accounts.dat`, and never paste your cookie anywhere.** Anyone who asks for it is trying to steal your account.
- Encryption can't protect you from malware already running on your PC. Don't run random "scripts" or "executors" next to this.
- Removing an account deletes it from this PC. To kill the login completely, use **Log out of all other sessions** in Roblox settings.

## How to use

1. Close **all** Roblox windows, then open DevRealm RbxMultiInstance. Check that **Multi-instance** (top right) is green.
2. Click **+ Add account** and log in. Repeat for each account.
3. Enter a **Place ID** (the number in the game's URL). The **Job ID** is optional and picks a specific server.
4. Select one or more accounts and click **Join**. They launch a few seconds apart.

Tips: **Hide names** blurs usernames (for streaming). Ctrl+A selects all, Delete removes, and Enter in the Place ID field joins.

Requirements: Windows 10/11, the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) and the WebView2 Runtime (already installed on almost every Windows 10/11 PC). The Microsoft Store version of Roblox isn't supported.

Follow the [Roblox Terms of Use](https://en.help.roblox.com/hc/articles/115004647846) and each game's rules. Use at your own risk.

## Change the logo

Replace both files in `src/assets/` and rebuild:

- `logo.png`: square PNG (512×512 is good), shown in the app's header
- `logo.ico`: Windows icon for the .exe, window and taskbar (include 16, 32, 48 and 256 px sizes)

Only use artwork you own or have permission to use.

## Verify your download

- Compare the SHA-256 in the release: `certutil -hashfile RbxMultiInstance.exe SHA256`
- Check GitHub built it from this repo: `gh attestation verify RbxMultiInstance.exe --repo YOUR-NAME/RbxMultiInstance`
- Or build it yourself:

```
dotnet publish src/RbxMultiInstance.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o out
```

(needs the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0))

## License

MIT. See [LICENSE](LICENSE). Not affiliated with or endorsed by Roblox Corporation.
