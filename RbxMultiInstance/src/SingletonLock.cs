using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace RbxMultiInstance;

/// <summary>
/// Multi-instance support. Two parts:
///
/// 1) Singleton names (required). Roblox checks for ROBLOX_singletonMutex / ROBLOX_singletonEvent /
///    ROBLOX_SingletonEvent to refuse a second client. We create them first, so every client
///    started afterwards thinks it's the only one. (Same as Roblox Account Manager.)
///    These names are per Windows session, so Roblox running in ANOTHER session (e.g. another
///    RDP login) doesn't block this - only Roblox already open in THIS session does.
///
/// 2) Shared login files (best effort). Roblox keeps the signed-in account in
///    %LOCALAPPDATA%\Roblox\LocalStorage\RobloxCookies.dat and appStorage.json, shared by every
///    client of the same Windows user - including clients in other RDP sessions. We open them
///    with no sharing allowed so clients can't switch each other's account (error 276).
///    If a client elsewhere has a file open, we keep multi-instance on and retry the file later.
///    (Same fix as evanovar/RobloxAccountManager, "_lock_roblox_storage_file".)
///
/// We only create handles inside this program. We never open, inject into, or modify the
/// Roblox process or its executable, and we never read or change the contents of those files.
/// </summary>
internal sealed class SingletonLock : IDisposable
{
    private const string MutexName = "ROBLOX_singletonMutex";
    private static readonly string[] EventNames = { "ROBLOX_singletonEvent", "ROBLOX_SingletonEvent" };
    private static readonly string[] SharedFiles = { "RobloxCookies.dat", "appStorage.json" };

    private static readonly string StorageFolder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "LocalStorage");

    private Mutex? _mutex;
    private bool _ownsMutex;
    private readonly List<EventWaitHandle> _events = new();
    private readonly Dictionary<string, FileStream> _fileLocks = new();

    /// <summary>Multi-instance is on (the singleton names are held).</summary>
    public bool IsHeld => _ownsMutex;

    /// <summary>Login files we couldn't lock yet because another Roblox client has them open.</summary>
    public IReadOnlyList<string> PendingFiles =>
        _ownsMutex ? SharedFiles.Where(f => !_fileLocks.ContainsKey(f)).ToList() : Array.Empty<string>();

    /// <summary>
    /// Turns multi-instance on. Returns false only if a Roblox client in THIS Windows session
    /// already holds the singleton names; <paramref name="problem"/> then says why.
    /// Login files that are in use elsewhere don't make it fail - see <see cref="PendingFiles"/>.
    /// Call on the UI thread (the same thread that later calls Release).
    /// </summary>
    public bool TryAcquire(out string? problem)
    {
        problem = null;
        if (_ownsMutex) { RetryPendingFiles(); return true; }

        try
        {
            _mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
            try
            {
                // Like Account Manager: confirm we really own it.
                _ownsMutex = createdNew || _mutex.WaitOne(TimeSpan.Zero, exitContext: false);
            }
            catch (AbandonedMutexException)
            {
                _ownsMutex = true; // previous owner exited without releasing - it's ours now
            }
            if (!_ownsMutex)
            {
                Release();
                problem = "A Roblox window in this session is already open (it holds Roblox's single-window lock). Close it, then turn multi-instance on.";
                return false;
            }

            foreach (string name in EventNames)
            {
                var ev = new EventWaitHandle(false, EventResetMode.ManualReset, name, out bool evCreated);
                _events.Add(ev);
                if (!evCreated)
                {
                    Release();
                    problem = $"A Roblox window in this session is already open (it created {name}). Close it, then turn multi-instance on.";
                    return false;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            Release();
            problem = "Couldn't create Roblox's single-window lock: " + ex.Message;
            return false;
        }

        RetryPendingFiles();
        return true;
    }

    /// <summary>Tries to lock any login files not locked yet. Safe to call repeatedly (e.g. on a timer).</summary>
    public void RetryPendingFiles()
    {
        if (!_ownsMutex) return;
        try { Directory.CreateDirectory(StorageFolder); } catch { return; }

        foreach (string file in SharedFiles)
        {
            if (_fileLocks.ContainsKey(file)) continue;
            FileStream? fs = null;
            try
            {
                // OpenOrCreate keeps existing data. FileShare.None stops any other program
                // (including Roblox) from opening, overwriting or truncating the file.
                fs = new FileStream(Path.Combine(StorageFolder, file), FileMode.OpenOrCreate,
                    FileAccess.Read, FileShare.None);
                fs.Lock(0, 0x7fffffff); // also cover the file growing
                _fileLocks[file] = fs;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                fs?.Dispose(); // in use by a Roblox client (maybe in another RDP session) - try later
            }
        }
    }

    /// <summary>Gives everything back. Roblox goes back to one client and normal login saving.</summary>
    public void Release()
    {
        foreach (var fs in _fileLocks.Values)
        {
            try { fs.Unlock(0, 0x7fffffff); } catch { }
            fs.Dispose();
        }
        _fileLocks.Clear();

        foreach (var ev in _events) ev.Dispose();
        _events.Clear();

        if (_mutex != null)
        {
            if (_ownsMutex)
            {
                try { _mutex.ReleaseMutex(); } catch (ApplicationException) { /* not owned by this thread */ }
            }
            _mutex.Dispose();
            _mutex = null;
        }
        _ownsMutex = false;
    }

    public void Dispose() => Release();
}
