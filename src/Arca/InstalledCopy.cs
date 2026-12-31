using System.Diagnostics;
using System.Runtime.InteropServices;
using Arca.Core;

namespace Arca;

/// <summary>This Arca and the one Integra lists as installed (see <see cref="IntegraInstall"/>).</summary>
internal static class InstalledCopy
{
    /// <summary>Set for the copy that was handed something, so two copies can never pass it back and forth.</summary>
    private const string HandedOver = "ARCA_HANDED_OVER";

    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static bool MayRegister(string exe) => IntegraInstall.OwnsRegistration(exe, IntegraInstall.Read(LocalAppData));

    /// <summary>
    /// When this is an older version Integra kept: starts the installed one with the same files and switches. False means
    /// go on here, also when the other copy wouldn't start, so the archive still opens.
    /// </summary>
    public static bool TryHandOver(string[] args)
    {
        bool handed = Environment.GetEnvironmentVariable(HandedOver) is not null;
        if (handed) Environment.SetEnvironmentVariable(HandedOver, null);   // not for programs started from here
        var exe = Environment.ProcessPath;
        if (handed || exe is null || AppBuild.IsTestBuild || !IntegraInstall.IsIntegrasCopy(exe, LocalAppData)) return false;
        if (IntegraInstall.HandOverTo(exe, LocalAppData, IntegraInstall.Read(LocalAppData)) is not { } current) return false;
        try
        {
            // The working folder stays as it is: a file name may be relative to it.
            var start = new ProcessStartInfo(current) { UseShellExecute = false };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            start.Environment[HandedOver] = "1";
            using var process = Process.Start(start);
            if (process is null) return false;
            AllowSetForegroundWindow(process.Id);   // its window comes to the front, as this one's would have
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);
}
