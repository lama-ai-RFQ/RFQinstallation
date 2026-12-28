using System.Diagnostics;
using RfqInstaller.Core.Database;
using RfqInstaller.Core.Services;
using RfqInstaller.Core.Networking;

namespace RfqInstaller.Core.Orchestration;

/// <summary>
/// Removes the application, its services and what it downloaded. By default the settings, documents and
/// database stay, with the database's engine, so that a new install goes on with them. Deleting them
/// (<c>deleteDatabase</c>) requires the user's explicit opt-in, and then the license key and stored
/// passwords go too. The database backups are always kept.
/// </summary>
public class UninstallOrchestrator
{
    /// <summary>Whether the license server freed this computer's device slot; null until tried.</summary>
    public bool? LicenseReleased { get; private set; }

    public async Task RunAsync(string installPath, bool deleteDatabase, IProgress<string> progress, CancellationToken cancellationToken)
    {
        if (Config.DefaultPaths.InstallFolderProblem(installPath) is { } problem)
            throw new InvalidOperationException(problem);
        using var setupLock = InstallOrchestrator.AcquireSetupLock();
        var nssmPath = Path.Combine(installPath, "nssm.exe");
        if (File.Exists(nssmPath))
        {
            var nssm = new NssmServiceManager(nssmPath);
            progress.Report("Stopping RFQ Application service...");
            if (await nssm.ExistsAsync("RFQapplication", cancellationToken).ConfigureAwait(false))
            {
                await nssm.RemoveAsync("RFQapplication", cancellationToken).ConfigureAwait(false);
            }

            progress.Report("Stopping RFQ Updater service...");
            if (await nssm.ExistsAsync("RFQUpdaterService", cancellationToken).ConfigureAwait(false))
            {
                await nssm.RemoveAsync("RFQUpdaterService", cancellationToken).ConfigureAwait(false);
            }
        }

        progress.Report("Closing RFQ Application...");
        CloseApplication(installPath);

        progress.Report("Releasing this computer's license...");
        LicenseReleased = await ReleaseLicenseAsync(installPath, cancellationToken).ConfigureAwait(false);

        progress.Report("Stopping the RFQ PostgreSQL service...");
        var control = new ServiceControl();
        await control.StopIfExistsAsync(PostgresProvisioner.ServiceName, cancellationToken).ConfigureAwait(false);
        if (deleteDatabase)
        {
            progress.Report("Removing PostgreSQL service and data...");
            var pgCtl = Path.Combine(installPath, "pgsql", "bin", "pg_ctl.exe");
            var dataDir = Path.Combine(installPath, "pgdata");
            var postgres = await control.QueryAsync(PostgresProvisioner.ServiceName, cancellationToken).ConfigureAwait(false);
            if (postgres.State != ServiceState.NotInstalled)
            {
                var result = await Processes.HiddenProcessRunner.RunAsync(
                    pgCtl, new[] { "unregister", "-N", PostgresProvisioner.ServiceName }, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (result.ExitCode != 0)
                    throw new IOException($"Could not unregister {PostgresProvisioner.ServiceName} (exit code {result.ExitCode}). The database has been kept.");
                await control.WaitUntilRemovedAsync(PostgresProvisioner.ServiceName, cancellationToken).ConfigureAwait(false);
            }
            if (Directory.Exists(dataDir))
            {
                Directory.Delete(dataDir, recursive: true);
            }
        }

        progress.Report("Removing the Windows Firewall rules...");
        await FirewallRule.RemoveAsync(FirewallRule.AppRuleName, cancellationToken).ConfigureAwait(false);
        await FirewallRule.RemoveAsync(FirewallRule.ThisComputerRuleName, cancellationToken).ConfigureAwait(false);

        progress.Report("Removing desktop shortcut...");
        // Matches the exact name/location InstallOrchestrator.CreateDesktopShortcut used — only
        // ever created for Standalone installs, but harmless to check unconditionally here.
        var shortcutPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "RFQ Application.lnk");
        if (File.Exists(shortcutPath))
        {
            File.Delete(shortcutPath);
        }
        Desktop.DesktopAppSetup.Remove();
        Certificates.CertificateTrust.TryRemove(installPath);

        progress.Report("Removing installed files...");
        if (Directory.Exists(installPath))
        {
            InstalledFiles.RemoveReplaceable(installPath);
            if (deleteDatabase)
            {
                InstalledFiles.RemoveData(installPath);
                Security.StoredCredentialsResolver.DeleteStored();
            }
        }
        RemoveApplicationFiles(installPath);

        progress.Report("Removing Add/Remove Programs entry...");
        UninstallRegistration.Unregister();
    }

    // The app frees its own device slot (RFQ_Application.exe --release-license): it holds the
    // device key and speaks the license server's protocol. Offline or failing, uninstall goes on
    // and the window says the slot is still taken. Runs after the services stop (they share the
    // credential file) and before the app's files are removed.
    internal static async Task<bool> ReleaseLicenseAsync(string installPath, CancellationToken cancellationToken)
    {
        var exe = Path.Combine(installPath, "RFQ_Application.exe");
        if (!File.Exists(exe))
            return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            var result = await Processes.HiddenProcessRunner.RunAsync(
                exe, new[] { "--release-license" }, installPath, cancellationToken: timeout.Token).ConfigureAwait(false);
            return result.ExitCode == 0;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    // An install that runs only while it is open has no service to stop: the app and its server may be
    // open now and would hold their files. PostgreSQL is left to its service, which stops it cleanly.
    private static void CloseApplication(string installPath)
    {
        var databaseEngine = Path.Combine(installPath, "pgsql");
        Processes.InstallDirectoryProcesses.Stop(
            Processes.InstallDirectoryProcesses.Find(installPath)
                .Where(process => !Processes.InstallDirectoryProcesses.IsUnderInstallDirectory(process.Path, databaseEngine)));
    }

    /// <summary>The database backups that stay in the install folder whatever is chosen, or null.</summary>
    public static string? KeptBackups(string installPath) => InstalledFiles.BackupsFolder(installPath);

    // Only the app's binaries and their runtime. The UI removes its own exe.
    internal static void RemoveApplicationFiles(string installPath)
    {
        if (Directory.Exists(installPath))
            InstalledFiles.RemoveProgram(installPath);
    }

    public static Process ScheduleUninstallerDeletion(string installPath, int processId)
    {
        // Windows locks the running exe. The helper only deletes that file, and the install folder
        // if nothing is left in it. Pass the paths as data, outside the command.
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command",
                "Wait-Process -Id $env:RFQ_UNINSTALL_PID -ErrorAction SilentlyContinue; " +
                "$ErrorActionPreference = 'Stop'; [IO.File]::Delete($env:RFQ_UNINSTALL_EXE); " +
                "if (!(Get-ChildItem -LiteralPath $env:RFQ_UNINSTALL_DIR -Force)) { [IO.Directory]::Delete($env:RFQ_UNINSTALL_DIR) }" },
            WorkingDirectory = Environment.SystemDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        startInfo.Environment["RFQ_UNINSTALL_PID"] = processId.ToString();
        startInfo.Environment["RFQ_UNINSTALL_EXE"] = Path.Combine(installPath, "RfqInstaller.Uninstall.exe");
        startInfo.Environment["RFQ_UNINSTALL_DIR"] = installPath;
        return Process.Start(startInfo) ?? throw new IOException("Could not start uninstaller cleanup.");
    }
}
