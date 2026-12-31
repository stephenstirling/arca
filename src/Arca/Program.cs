using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Arca;

/// <summary>
/// Custom entry point so the command-line switches Integra uses (--version, --status, --quit) answer
/// before any window or WinRT start-up. Unlike Porta, Arca is not single-instance: each archive can have its own window.
/// </summary>
public static class Program
{
    [DllImport("Microsoft.ui.xaml.dll")]
    private static extern void XamlCheckProcessRequirements();

    [STAThread]
    private static int Main(string[] args)
    {
        // Arca starts itself like this to open pictures from archives, away from its own window (see PictureDecoder).
        if (args.Length == 2 && args[0] == Arca.Core.PictureDecoder.Switch) return PictureHelper.Run(args[1]);

        if (Cli.TryRun(args) is int exitCode) return exitCode;

        // An older version Integra kept, still started by an old "Open with" entry or shortcut: the installed one takes over.
        if (InstalledCopy.TryHandOver(args)) return 0;

        // Files dropped onto an archive in File Explorer (src/Arca.Shell/ArchiveDropHandler.cpp): --drop-onto "archive" "list".
        if (args.Length == 3 && args[0].Equals("--drop-onto", StringComparison.OrdinalIgnoreCase) && File.Exists(args[1]))
        {
            try { App.DropRequest = (Path.GetFullPath(args[1]), Arca.Core.DropList.Read(args[2], args[1])); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { App.DropRequest = (Path.GetFullPath(args[1]), Array.Empty<string>()); }
        }
        else if (ShellRequest.Parse(args) is { } request)
        {
            // Before any window: another Arca may already be collecting this selection.
            App.ShellRequest = request.Gather();
            if (App.ShellRequest is null) return 0;
        }

        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            XamlCheckProcessRequirements();
            Application.Start(p =>
            {
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                _ = new App();
            });
            return 0;
        }
        catch (Exception ex)
        {
            // e.g. a missing Windows App SDK file: say so rather than closing without a word.
            CrashReport.Show("startup", ex);
            return 1;
        }
    }
}
