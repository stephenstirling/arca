using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Arca;

/// <summary>
/// Registers Arca's sparse identity package so Windows 11 can load its IExplorerCommand extension. Windows only accepts
/// the package when the user's PC trusts Arca's self-made certificate. Arca no longer asks anyone to do that: by default
/// its commands are in the classic menu ("Show more options"). Where the certificate is already trusted, this still runs.
/// </summary>
internal static class SparsePackage
{
    private const string PackageName = "StephenStirling.Arca";
    private static string LogPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Arca", "explorer-integration.log");

    public static bool HasIdentityPackage => File.Exists(Path.Combine(AppContext.BaseDirectory, "Arca.Identity.msix"));

    private static string MarkerPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Arca", "explorer-location.txt");

    public static bool HasRegistrationMarker => File.Exists(MarkerPath);

    /// <summary>True when the package was registered against the folder this Arca runs from (cheap: reads a marker file, starts no process).</summary>
    public static bool IsRegisteredHere
    {
        get
        {
            var external = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            try { return File.Exists(MarkerPath) && string.Equals(File.ReadAllText(MarkerPath).Trim(), external, StringComparison.OrdinalIgnoreCase); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>
    /// True when the modern menu is registered for this copy of Arca. Starts PowerShell only when it has to register:
    /// a package and a trusted certificate are present and the registration doesn't already point here.
    /// False means the caller should keep the registry-based menu.
    /// </summary>
    public static bool EnsureRegistered()
    {
        if (!HasIdentityPackage || !IsSigningCertificateTrusted()) return false;
        return IsRegisteredHere || Register();
    }

    public static bool Register()
    {
        var package = Path.Combine(AppContext.BaseDirectory, "Arca.Identity.msix");
        if (!File.Exists(package)) return false;
        if (!IsSigningCertificateTrusted())
        {
            Log("Arca's commands are under \"Show more options\" (the modern Windows 11 menu needs a trusted certificate, which Arca doesn't ask for).");
            return false;
        }
        var external = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var marker = MarkerPath;
        var script = "$ErrorActionPreference = 'Stop'; " +
            "$package = Get-AppxPackage -Name '" + PackageName + "'; " +
            "$marker = '" + Escape(marker) + "'; " +
            "if ($package -and (($package.InstallLocation -eq '" + Escape(external) + "' -or ((Test-Path $marker) -and ((Get-Content $marker -Raw).Trim() -eq '" + Escape(external) + "'))))) { " +
            "New-Item -ItemType Directory -Force (Split-Path $marker) | Out-Null; Set-Content -Path $marker -Value '" + Escape(external) + "'; exit 0 }; " +
            "if ($package) { Remove-AppxPackage -Package $package.PackageFullName -ErrorAction Stop }; " +
            "Add-AppxPackage -Path '" + Escape(package) + "' -ExternalLocation '" + Escape(external) + "' -ForceUpdateFromAnyVersion -ErrorAction Stop; " +
            "New-Item -ItemType Directory -Force (Split-Path $marker) | Out-Null; Set-Content -Path $marker -Value '" + Escape(external) + "'";
        return RunPowerShell(script, "register");
    }

    public static bool Unregister()
    {
        var marker = MarkerPath;
        var script = "$ErrorActionPreference = 'Stop'; Get-AppxPackage -Name '" + PackageName + "' | Remove-AppxPackage -ErrorAction SilentlyContinue; Remove-Item '" + Escape(marker) + "' -Force -ErrorAction SilentlyContinue";
        return RunPowerShell(script, "unregister");
    }

    public static bool IsSigningCertificateTrusted()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Arca-signing.cer");
        if (!File.Exists(path)) return false;
        try
        {
            using var certificate = new X509Certificate2(path);
            using var store = new X509Store(StoreName.TrustedPeople, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly);
            return store.Certificates.Find(X509FindType.FindByThumbprint, certificate.Thumbprint, validOnly: false).Count > 0;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            Log("Could not verify the signing certificate: " + ex.Message);
            return false;
        }
    }

    /// <summary>Milliseconds. Registering a package normally takes a few seconds; a hung call must not block the background task forever.</summary>
    private const int PowerShellTimeout = 120_000;

    private static bool RunPowerShell(string script, string operation)
    {
        try
        {
            var start = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("-NoLogo");
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-WindowStyle");
            start.ArgumentList.Add("Hidden");
            start.ArgumentList.Add("-ExecutionPolicy");
            start.ArgumentList.Add("Bypass");
            start.ArgumentList.Add("-Command");
            start.ArgumentList.Add(script);
            using var process = Process.Start(start);
            if (process is null) throw new InvalidOperationException("PowerShell did not start.");
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(PowerShellTimeout))
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                Log($"Could not {operation} the Windows 11 context menu: PowerShell did not finish within {PowerShellTimeout / 1000} seconds.");
                return false;
            }
            var output = outputTask.GetAwaiter().GetResult();
            var error = errorTask.GetAwaiter().GetResult();
            if (process.ExitCode == 0) return true;
            Log($"Could not {operation} the Windows 11 context menu (exit {process.ExitCode}): {error} {output}");
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            Log($"Could not {operation} the Windows 11 context menu: {ex.Message}");
            return false;
        }
    }

    private static string Escape(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"[{DateTimeOffset.Now:O}] {message}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}