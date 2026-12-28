using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;
using RfqInstaller.Core.Database;
using RfqInstaller.Core.Models;

namespace RfqInstaller.Core.Orchestration;

/// <summary>
/// An RFQ Application install already on this machine, as found by <see cref="ExistingInstallDetector"/>.
/// <paramref name="Uninstalled"/>: the application itself was removed and only what the uninstaller keeps
/// (settings, and the database unless it was deleted) is still in the folder.
/// </summary>
public record ExistingInstallation(
    string InstallPath,
    InstallMode Mode,
    string? ServiceAccountName,
    string? InstalledVersion,
    bool Uninstalled = false);

/// <summary>
/// Finds an existing install so the wizard can offer Repair. An install folder is any candidate
/// folder holding an .env file. Candidates are checked in order: the RFQapplication service's NSSM
/// AppDirectory, the folder the RFQPostgreSQL service runs from, the Add/Remove Programs entry, and
/// the wizard's default path. This also finds older installations on another drive that have
/// no uninstall registration. A folder the application was uninstalled from is found too, marked as such:
/// there is nothing to repair in it, but a new install goes on with its settings and database.
/// Detection is read-only.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ExistingInstallDetector
{
    public const string DefaultInstallPath = @"C:\Program Files\RFQ Application";

    private const string ServicesKey = @"SYSTEM\CurrentControlSet\Services\";
    private const string AppServiceName = "RFQapplication";
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\RFQApplication";

    internal static string? ReadServiceAccount(string serviceName) =>
        ReadLocalMachineValue(ServicesKey + serviceName, "ObjectName");

    public static ExistingInstallation? Detect()
    {
        var appServiceDirectory = ReadLocalMachineValue(ServicesKey + AppServiceName + @"\Parameters", "AppDirectory");
        var serviceAccount = ReadServiceAccount(AppServiceName);
        var postgresImagePath = ReadLocalMachineValue(ServicesKey + PostgresProvisioner.ServiceName, "ImagePath");
        var uninstallLocation = ReadLocalMachineValue(UninstallKey, "InstallLocation");

        return Select(
            new[]
            {
                appServiceDirectory,
                InstallDirFromPostgresImagePath(postgresImagePath),
                uninstallLocation,
                DefaultInstallPath,
            },
            appServiceDirectory,
            serviceAccount,
            uninstallLocation);
    }

    internal static ExistingInstallation? Select(
        IEnumerable<string?> candidates,
        string? appServiceDirectory,
        string? serviceAccount,
        string? uninstallLocation = null)
    {
        ExistingInstallation? uninstalled = null;
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var installPath = Normalize(candidate);
            if (!File.Exists(Path.Combine(installPath, ".env")))
            {
                continue;
            }

            var isService = IsSameFolder(installPath, appServiceDirectory);
            // A damaged install can lack its exe, so the service or the Installed Apps entry also shows it.
            if (!isService && !IsSameFolder(installPath, uninstallLocation) &&
                !File.Exists(Path.Combine(installPath, "RFQ_Application.exe")))
            {
                uninstalled ??= new ExistingInstallation(installPath, InstallMode.Standalone, null, null, Uninstalled: true);
                continue;
            }

            return new ExistingInstallation(
                installPath,
                isService ? InstallMode.WindowsService : InstallMode.Standalone,
                isService ? serviceAccount : null,
                ReadInstalledVersion(installPath));
        }

        return uninstalled;
    }

    private static bool IsSameFolder(string installPath, string? other) =>
        !string.IsNullOrWhiteSpace(other) &&
        string.Equals(installPath, Normalize(other), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// pg_ctl registers the service as <c>"{install}\pgsql\bin\pg_ctl.exe" runservice -N ... -D ...</c>;
    /// the install folder is three levels above pg_ctl.exe.
    /// </summary>
    internal static string? InstallDirFromPostgresImagePath(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
        {
            return null;
        }

        var trimmed = imagePath.Trim();
        string exePath;
        if (trimmed.StartsWith('"'))
        {
            var closingQuote = trimmed.IndexOf('"', 1);
            if (closingQuote < 0)
            {
                return null;
            }

            exePath = trimmed[1..closingQuote];
        }
        else
        {
            var exeEnd = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeEnd < 0)
            {
                return null;
            }

            exePath = trimmed[..(exeEnd + ".exe".Length)];
        }

        if (!string.Equals(Path.GetFileName(exePath), "pg_ctl.exe", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var binDir = Path.GetDirectoryName(exePath);
        var pgsqlDir = binDir is null ? null : Path.GetDirectoryName(binDir);
        return pgsqlDir is null ? null : Path.GetDirectoryName(pgsqlDir);
    }

    internal static string? ReadInstalledVersion(string installPath)
    {
        try
        {
            var manifestPath = Path.Combine(installPath, "local_manifest.json");
            if (File.Exists(manifestPath))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
                // Releases name it "release_version"; older manifests used "version".
                foreach (var key in new[] { "release_version", "version" })
                {
                    if (document.RootElement.ValueKind == JsonValueKind.Object &&
                        document.RootElement.TryGetProperty(key, out var version) &&
                        version.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(version.GetString()))
                    {
                        return version.GetString()!.Trim();
                    }
                }

                return null;
            }

            // Only installs from before the manifest: builds stopped writing version.txt, and one
            // left behind by an older install names that install's version.
            var versionFile = Path.Combine(installPath, "version.txt");
            if (File.Exists(versionFile))
            {
                var text = File.ReadAllText(versionFile).Trim();
                return text.Length > 0 ? text : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // The version is only shown for information; a damaged manifest is one reason to repair.
        }

        return null;
    }

    private static string Normalize(string path) =>
        Path.GetFullPath(path.Trim().Trim('"')).TrimEnd('\\', '/');

    private static string? ReadLocalMachineValue(string keyPath, string valueName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(keyPath);
            return key?.GetValue(valueName) as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}
