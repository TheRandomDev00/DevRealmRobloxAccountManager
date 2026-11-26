using System.Drawing;
using System.Windows.Forms;

namespace RbxMultiInstance;

internal static class AppInfo
{
    public const string Name = "DevRealm RbxMultiInstance";

    /// <summary>The icon built into the .exe (src/assets/logo.ico).</summary>
    public static Icon Icon { get; } = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
}
