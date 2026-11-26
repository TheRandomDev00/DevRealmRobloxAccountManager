using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace RbxMultiInstance;

/// <summary>
/// Lists visible top-level windows titled "Roblox" that belong to the Roblox player.
/// Uses only the window list (EnumWindows). It does not open the Roblox process,
/// which Roblox's anti-cheat protects anyway.
/// </summary>
internal static class RobloxWindowFinder
{
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int max);

    public static HashSet<IntPtr> Find()
    {
        var found = new HashSet<IntPtr>();
        var title = new StringBuilder(64);
        var cls = new StringBuilder(128);

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;

            title.Clear();
            GetWindowText(hWnd, title, title.Capacity);
            if (title.ToString() != "Roblox") return true;

            // Skip browser tabs and other apps that happen to be titled "Roblox".
            cls.Clear();
            GetClassName(hWnd, cls, cls.Capacity);
            string c = cls.ToString();
            if (c.StartsWith("Chrome_", StringComparison.Ordinal) || c.StartsWith("Mozilla", StringComparison.Ordinal) ||
                c == "ApplicationFrameWindow" || c.StartsWith("WindowsForms", StringComparison.Ordinal))
                return true;

            found.Add(hWnd);
            return true;
        }, IntPtr.Zero);

        return found;
    }
}
