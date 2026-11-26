using System;
using System.Threading;
using System.Windows.Forms;

namespace RbxMultiInstance;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // Allow only one copy of this tool.
        using var self = new Mutex(true, "DevRealm_RbxMultiInstance_SelfLock", out bool firstCopy);
        if (!firstCopy)
        {
            MessageBox.Show(AppInfo.Name + " is already open.", AppInfo.Name,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        LoginForm.CleanupLeftoverProfiles();
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}
