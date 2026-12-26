using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        string exeDir = AppDomain.CurrentDomain.BaseDirectory;
        string relativeCore = Path.Combine(exeDir, "app", "ServerPulseStudio.Core.exe");
        string releaseCore = Path.Combine(exeDir, "bin", "Release", "net10.0-windows", "ServerPulseStudio.Core.exe");
        string debugCore = Path.Combine(exeDir, "bin", "Debug", "net10.0-windows", "ServerPulseStudio.Core.exe");

        string target = File.Exists(relativeCore) ? relativeCore
            : File.Exists(releaseCore) ? releaseCore
            : debugCore;

        if (!File.Exists(target))
        {
            MessageBox.Show(
                "Could not locate ServerPulseStudio.Core.exe.\nExpected at:\n" + relativeCore,
                "ServerPulse Studio",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return;
        }

        var psi = new ProcessStartInfo(target)
        {
            WorkingDirectory = Path.GetDirectoryName(target) ?? exeDir,
            UseShellExecute = false
        };
        if (args != null && args.Length > 0)
        {
            psi.Arguments = string.Join(" ", args);
        }

        Process.Start(psi);
    }
}
