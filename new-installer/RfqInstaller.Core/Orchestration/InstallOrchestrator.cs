using System.Globalization;
using RfqInstaller.Core.Archive;
using RfqInstaller.Core.Certificates;
using RfqInstaller.Core.Config;
using RfqInstaller.Core.Database;
using RfqInstaller.Core.Desktop;
using RfqInstaller.Core.Elevation;
using RfqInstaller.Core.Licensing;
using RfqInstaller.Core.Models;
using RfqInstaller.Core.Networking;
using RfqInstaller.Core.Processes;
using RfqInstaller.Core.Releases;
using RfqInstaller.Core.Security;
using RfqInstaller.Core.Services;
using RfqInstaller.Core.Shortcuts;
using System.Security.AccessControl;
using System.Security.Principal;

namespace RfqInstaller.Core.Orchestration;

public record InstallStepProgress(string StepName, double FractionComplete, string? Detail);

public record InstallResult(
    bool Success,
    string? ErrorMessage,
    string? MainExecutablePath,
    Exception? Cause = null,
    string? DesktopAppPath = null,
    string? Warning = null);

/// <summary>
/// Drives the real install sequence end to end — this is what replaces InstallingPage's fake
/// Task.Delay animation. Every step reports real progress; a failure stops the sequence and
/// surfaces the actual error instead of always "succeeding" like the demo did.
/// </summary>
public class InstallOrchestrator
{
    private const string AppServiceName = "RFQapplication";
    private const string UpdaterServiceName = "RFQUpdaterService";

    private readonly LicenseBrokerClient? _brokerClient;
    private readonly HttpDownloader _downloader;
    private readonly IInstallInteraction? _interaction;
    private readonly string _bundledNssmPath;
    private readonly string? _bundledUninstallerPath;

    public InstallOrchestrator(
        string bundledNssmPath,
        string? bundledUninstallerPath = null,
        LicenseBrokerClient? brokerClient = null,
        HttpDownloader? downloader = null,
        IInstallInteraction? interaction = null)
    {
        _bundledNssmPath = bundledNssmPath;
        _bundledUninstallerPath = bundledUninstallerPath;
        _brokerClient = brokerClient;
        _downloader = downloader ?? new HttpDownloader();
        _interaction = interaction;
    }

    public async Task<InstallResult> RunAsync(InstallPlan plan, IProgress<InstallStepProgress> progress, CancellationToken cancellationToken)
    {
        using var ownedBrokerClient = _brokerClient is null
            ? new LicenseBrokerClient(baseUrl: plan.BrokerUrl)
            : null;
        var brokerClient = _brokerClient ?? ownedBrokerClient!;

        try
        {
            if (plan.Mode == InstallMode.WindowsService && plan.ServiceAccount == ServiceAccountKind.NetworkService)
                return new InstallResult(false, WindowsCredentialPrompt.UpdaterAccountRequirement, null);

            progress.Report(new InstallStepProgress("Validating license key", 0.0, null));
            var localCheck = LocalLicenseValidator.Validate(plan.LicenseKey);
            if (!localCheck.SignatureValid || localCheck.Expired)
            {
                return new InstallResult(false, localCheck.Message, null);
            }
            if (DefaultPaths.InstallFolderProblem(plan.InstallPath) is { } problem)
                return new InstallResult(false, problem, null);

            if (OperatingSystem.IsWindows() && !ElevationHelper.IsElevated())
                return new InstallResult(false, "Administrator approval is required to install the PostgreSQL service.", null);
            if (PasswordReset.Problem(ManagedPassword.Settings, plan.SettingsPassword) is { } settingsProblem)
                return new InstallResult(false, $"Settings password: {settingsProblem}", null);

            if (plan.Mode == InstallMode.WindowsService && plan.ServiceAccount == ServiceAccountKind.CurrentUser)
            {
                var credentials = new WindowsAccountCredentials(ServiceAccountName(plan), plan.ServiceAccountPassword ?? "");
                if (credentials.Password.Length == 0 || !WindowsCredentialPrompt.TryValidateLogon(credentials, out _))
                    return new InstallResult(false, "Confirm the Windows service account and its password before installing.", null);
            }

            using var setupLock = AcquireSetupLock();
            bool hasDatabase = PostgresProvisioner.IsAlreadyInitialized(plan.InstallPath);
            if (!plan.AutoGeneratePostgresPasswords)
            {
                foreach (var value in hasDatabase ? new[] { plan.CustomRfqUserPassword }
                    : new[] { plan.CustomSqlSuperUserPassword, plan.CustomRfqUserPassword })
                {
                    if (value is null || value.Length < 8)
                        return new InstallResult(false, "Custom database passwords must be at least 8 characters.", null);
                    if (PasswordPolicy.StorageProblem(value) is { } storageProblem)
                        return new InstallResult(false, $"Database password: {storageProblem}", null);
                }
            }
            string superUserPassword;
            if (hasDatabase)
            {
                var existing = StoredCredentialsResolver.ResolveAll(plan.InstallPath)
                    .FirstOrDefault(c => c.EnvKey == "SQL_SUPER_USER");
                superUserPassword = existing?.Value
                    ?? throw new InvalidOperationException(
                        "Found an existing PostgreSQL data directory, but its superuser password could not be recovered " +
                        "from Credential Manager or .env. Restore the credential or use the password reset in Repair.");
            }
            else if (!plan.AutoGeneratePostgresPasswords &&
                     !string.IsNullOrWhiteSpace(plan.CustomSqlSuperUserPassword))
            {
                superUserPassword = plan.CustomSqlSuperUserPassword;
            }
            else
            {
                superUserPassword = PasswordGenerator.Generate();
            }

            var release = await brokerClient.ActivateAndGetSignedWindowsReleaseAsync(
                plan.LicenseKey,
                plan.UpdateChannel,
                cancellationToken).ConfigureAwait(false);

            var provisioner = await PrepareDatabaseAsync(brokerClient, plan.InstallPath,
                hasDatabase ? superUserPassword : null, progress, cancellationToken).ConfigureAwait(false);

            var downloadCacheDir = DownloadCacheDir;
            if (plan.CleanReinstall && Directory.Exists(downloadCacheDir))
            {
                Directory.Delete(downloadCacheDir, recursive: true);
            }
            Directory.CreateDirectory(downloadCacheDir);
            Directory.CreateDirectory(plan.InstallPath);

            progress.Report(new InstallStepProgress("Downloading application components", 0.1, null));
            await DownloadAndExtractComponentsAsync(release, downloadCacheDir, plan.InstallPath, progress, cancellationToken)
                .ConfigureAwait(false);

            var appUserPassword = !plan.AutoGeneratePostgresPasswords &&
                                  !string.IsNullOrWhiteSpace(plan.CustomRfqUserPassword)
                ? plan.CustomRfqUserPassword
                : PasswordGenerator.Generate();
            var settingsPassword = plan.SettingsPassword;

            // initdb makes this password authoritative before the rest of database/application
            // setup runs. Persist it first so a failure after initdb cannot leave an initialized
            // pgdata directory whose generated password is lost on Retry.
            PersistSuperUserPasswordForRecovery(plan, superUserPassword);

            progress.Report(new InstallStepProgress("Setting up database", 0.45, null));
            var pgProgress = new Progress<string>(msg => progress.Report(new InstallStepProgress("Setting up database", 0.45, msg)));
            var instance = await provisioner.ProvisionAsync(
                    plan.InstallPath,
                    superUserPassword,
                    pgProgress,
                    cancellationToken)
                .ConfigureAwait(false);
            await DatabaseSetup.EnsureDatabaseAndUserAsync(instance.Port, superUserPassword, appUserPassword, pgProgress, cancellationToken)
                .ConfigureAwait(false);

            progress.Report(new InstallStepProgress("Configuring application", 0.65, null));
            ConfigureApplication(
                plan,
                release.Release,
                localCheck,
                instance.Port,
                superUserPassword,
                appUserPassword,
                settingsPassword);

            progress.Report(new InstallStepProgress("Generating security certificate", 0.7, null));
            SelfSignedCertGenerator.GenerateIfMissing(plan.InstallPath, plan.ServerUrl);
            var trustWarning = CertificateTrust.TryTrust(plan.InstallPath);

            var mainExePath = Path.Combine(plan.InstallPath, "RFQ_Application.exe");

            if (plan.Mode == InstallMode.WindowsService)
            {
                progress.Report(new InstallStepProgress("Registering Windows service", 0.8, null));
                await RegisterServicesAsync(plan, mainExePath, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                progress.Report(new InstallStepProgress("Finishing standalone install", 0.8, null));
                // The signed-in user runs a standalone install; it writes logs and data in its folder.
                GrantAppAccess(plan.InstallPath, SignedInSid(plan));
            }

            progress.Report(new InstallStepProgress("Setting up the Scint app", 0.9, null));
            var desktopAppPath = DesktopAppSetup.Configure(
                plan.InstallPath, plan.Mode, plan.LicenseKey, plan.CreateDesktopShortcut, desktopDirectory: plan.SignedInUserDesktop);
            if (desktopAppPath is null && plan.Mode == InstallMode.Standalone && plan.CreateDesktopShortcut)
            {
                CreateDesktopShortcut(mainExePath, plan.InstallPath, plan.SignedInUserDesktop);
            }

            if (plan.CleanupAfterInstall && Directory.Exists(downloadCacheDir))
            {
                Directory.Delete(downloadCacheDir, recursive: true);
            }

            InstallUninstaller(plan.InstallPath);

            var warning = await ApplyFirewallAsync(plan.AllowNetworkAccess, NetworkPorts(plan.InstallPath), progress, cancellationToken)
                .ConfigureAwait(false);
            await AvoidFirewallQuestionsAsync(plan.Mode, plan.InstallPath, cancellationToken).ConfigureAwait(false);

            progress.Report(new InstallStepProgress("Finishing up", 1.0, null));
            return new InstallResult(true, null, mainExePath, DesktopAppPath: desktopAppPath, Warning: Warnings(trustWarning, warning));
        }
        catch (OperationCanceledException)
        {
            return new InstallResult(false, "Installation was cancelled.", null);
        }
        catch (Exception ex)
        {
            return new InstallResult(false, FormatFailure(ex), null, ex);
        }
    }

    /// <summary>
    /// Re-downloads the application and updater into an existing install, then brings its database
    /// and services back up. .env, Credential Manager entries, the encryption key and the database
    /// are kept exactly as they are. Every check that can stop a repair runs before anything on
    /// disk changes.
    /// </summary>
    /// <summary>The port the app listens on: PORT in the install's .env, else the app's default 8000.</summary>
    public static int AppPort(string installPath) =>
        int.TryParse(EnvFileReader.Read(installPath).GetValueOrDefault("PORT"), out var port) && port is > 0 and <= 65535
            ? port
            : DefaultAppPort;

    public const int DefaultAppPort = 8000;

    /// <summary>Where a browser returns after signing in (OAUTH_PORT_LOGIN) and after connecting a mailbox (OAUTH_PORT_SEND_RECEIVE).</summary>
    public static readonly (string Key, int Default)[] SignInPorts = { ("OAUTH_PORT_LOGIN", 8502), ("OAUTH_PORT_SEND_RECEIVE", 8503) };

    /// <summary>
    /// The ports other computers reach: the app's, and the two email sign-in ports, whose page the
    /// browser opens on this computer when someone elsewhere signs in or connects a mailbox.
    /// </summary>
    public static IReadOnlyList<int> NetworkPorts(string installPath)
    {
        var env = EnvFileReader.Read(installPath);
        var ports = new List<int> { AppPort(installPath) };
        foreach (var (key, fallback) in SignInPorts)
        {
            var port = int.TryParse(env.GetValueOrDefault(key), out var value) && value is > 0 and <= 65535 ? value : fallback;
            if (!ports.Contains(port))
                ports.Add(port);
        }
        return ports;
    }

    /// <summary>
    /// The address people open in a browser: SERVER_URL plus the install's PORT, unless SERVER_URL
    /// names a port itself (the same rule the desktop app uses). No trailing slash.
    /// </summary>
    public static string BrowserAddress(string serverUrl, string installPath) =>
        DesktopAppSetup.AppUrl(serverUrl, AppPort(installPath).ToString(System.Globalization.CultureInfo.InvariantCulture))
            .TrimEnd('/');

    /// <summary>
    /// Add (or move) the inbound rule for <paramref name="ports"/>, or remove it. A firewall failure
    /// doesn't fail the install, since the app works on this computer either way; it is returned as
    /// a warning for the Finish page.
    /// </summary>
    internal static async Task<string?> ApplyFirewallAsync(
        bool allow, IReadOnlyList<int> ports, IProgress<InstallStepProgress> progress, CancellationToken cancellationToken)
    {
        progress.Report(new InstallStepProgress("Configuring Windows Firewall", 0.95, null));
        try
        {
            if (allow)
            {
                await FirewallRule.EnsureAsync(FirewallRule.AppRuleName, ports, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await FirewallRule.RemoveAsync(FirewallRule.AppRuleName, cancellationToken).ConfigureAwait(false);
            }
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return allow ? FirewallWarning(ports, ex.Message) : null;
        }
    }

    /// <summary>
    /// Windows never asks about a service, only about an install that runs while it is open. Without
    /// the rules it asks and the app works on this computer whatever the answer, so a failure is no
    /// reason to fail the install or to warn.
    /// </summary>
    internal static async Task AvoidFirewallQuestionsAsync(
        InstallMode mode, string installPath, CancellationToken cancellationToken)
    {
        if (mode != InstallMode.Standalone)
            return;
        try
        {
            await FirewallRule.EnsureThisComputerAsync(installPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    public static string FirewallWarning(IReadOnlyList<int> ports, string reason) =>
        $"Other computers can't connect yet: the Windows Firewall rule could not be added ({reason}). " +
        $"Allow inbound TCP {(ports.Count == 1 ? "port" : "ports")} {string.Join(", ", ports)}, or run Setup again and choose Repair.";

    public async Task<InstallResult> RepairAsync(RepairPlan plan, IProgress<InstallStepProgress> progress, CancellationToken cancellationToken)
    {
        try
        {
            progress.Report(new InstallStepProgress("Checking the existing installation", 0.0, null));
            if (DefaultPaths.InstallFolderProblem(plan.InstallPath) is { } problem)
                return new InstallResult(false, problem, null);
            using var setupLock = AcquireSetupLock();
            var readiness = RepairPreflight.Check(plan.InstallPath, plan.RepairDatabase);
            if (!readiness.CanRepair)
            {
                return new InstallResult(false, string.Join(Environment.NewLine + Environment.NewLine, readiness.Problems), null);
            }

            if (OperatingSystem.IsWindows() && !ElevationHelper.IsElevated())
                return new InstallResult(false, "Administrator approval is required to repair this installation.", null);

            var nssm = new NssmServiceManager(File.Exists(_bundledNssmPath) ? _bundledNssmPath : "nssm.exe");
            if (plan.Mode == InstallMode.WindowsService)
            {
                var updaterAccount = ExistingInstallDetector.ReadServiceAccount(UpdaterServiceName);
                if (AccountIdentity.TryResolve(updaterAccount)?.Equals(AccountIdentity.NetworkService) == true)
                    return new InstallResult(false, WindowsCredentialPrompt.UpdaterAccountRequirement +
                        " Run Setup and choose Install to change the service account.", null);

                foreach (var serviceName in new[] { AppServiceName, UpdaterServiceName })
                {
                    if (!await nssm.ExistsAsync(serviceName, cancellationToken).ConfigureAwait(false))
                    {
                        return new InstallResult(
                            false,
                            $"The {serviceName} Windows service is missing. Repair can't recreate it without the service account's " +
                            "Windows password. Run Setup and choose Install instead; your database is kept either way.",
                            null);
                    }
                }
            }

            using var ownedBrokerClient = _brokerClient is null
                ? new LicenseBrokerClient(baseUrl: readiness.BrokerUrl)
                : null;
            var brokerClient = _brokerClient ?? ownedBrokerClient!;

            progress.Report(new InstallStepProgress("Validating license key", 0.05, null));
            var release = await brokerClient.ActivateAndGetSignedWindowsReleaseAsync(
                readiness.LicenseKey!,
                readiness.UpdateChannel,
                cancellationToken).ConfigureAwait(false);

            var provisioner = readiness.HasBundledDatabase
                ? await PrepareDatabaseAsync(brokerClient, plan.InstallPath, readiness.SuperUserPassword, progress, cancellationToken)
                    .ConfigureAwait(false)
                : null;

            // A repair shouldn't reuse whatever an earlier run left in the download cache.
            var downloadCacheDir = DownloadCacheDir;
            if (Directory.Exists(downloadCacheDir))
            {
                Directory.Delete(downloadCacheDir, recursive: true);
            }
            Directory.CreateDirectory(downloadCacheDir);

            progress.Report(new InstallStepProgress("Downloading application components", 0.1, null));
            await DownloadAndExtractComponentsAsync(release, downloadCacheDir, plan.InstallPath, progress, cancellationToken,
                    discardMultipartParts: true)
                .ConfigureAwait(false);

            // Installs from the legacy installer use a system-wide Postgres instead of pgdata. Repair
            // leaves that database alone; only the private, installer-owned instance (stopped above
            // so its files could be replaced) is started again.
            if (provisioner is not null)
            {
                progress.Report(new InstallStepProgress("Starting database", 0.45, null));
                var pgProgress = new Progress<string>(msg => progress.Report(new InstallStepProgress("Starting database", 0.45, msg)));
                var instance = await provisioner.StartExistingAsync(plan.InstallPath, pgProgress, cancellationToken)
                    .ConfigureAwait(false);

                if (plan.RepairDatabase)
                {
                    progress.Report(new InstallStepProgress("Checking database", 0.55, null));
                    // Same rfq_user password as before, so .env/Credential Manager stay valid; this
                    // only re-applies the database, role and grants if any of them went missing.
                    await DatabaseSetup.EnsureDatabaseAndUserAsync(
                            instance.Port,
                            readiness.SuperUserPassword!,
                            readiness.AppUserPassword!,
                            pgProgress,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            progress.Report(new InstallStepProgress("Restoring license configuration", 0.65, null));
            // Installs from before Setup granted this can't check for updates without administrator rights.
            foreach (var account in RepairedAppAccounts(plan, ExistingInstallDetector.ReadServiceAccount))
            {
                GrantLicenseAccess(account, WindowsDpapiCredentialStore.DefaultFolder);
            }
            var license = readiness.License!;
            UserConfigWriter.WriteLicense(
                plan.InstallPath,
                readiness.LicenseKey!,
                license.CustomerId,
                license.Features,
                license.Limits);

            progress.Report(new InstallStepProgress("Checking security certificate", 0.7, null));
            SelfSignedCertGenerator.GenerateIfMissing(plan.InstallPath);
            var trustWarning = CertificateTrust.TryTrust(plan.InstallPath);
            // Repair re-downloads the app, which may now ship Scint.exe; keep the shortcut the install had.
            var hadShortcut = File.Exists(DesktopAppSetup.DesktopShortcutPath(DesktopAppSetup.ShortcutName, plan.SignedInUserDesktop))
                || File.Exists(DesktopAppSetup.DesktopShortcutPath(DesktopAppSetup.LegacyShortcutName, plan.SignedInUserDesktop));
            var repairedDesktopApp = DesktopAppSetup.Configure(
                plan.InstallPath, plan.Mode, readiness.LicenseKey!, hadShortcut, desktopDirectory: plan.SignedInUserDesktop);

            if (plan.Mode == InstallMode.WindowsService)
            {
                progress.Report(new InstallStepProgress("Restarting Windows services", 0.8, null));
                await nssm.StartAsync(AppServiceName, cancellationToken).ConfigureAwait(false);
                await nssm.StartAsync(UpdaterServiceName, cancellationToken).ConfigureAwait(false);
            }

            if (plan.CleanupAfterInstall && Directory.Exists(downloadCacheDir))
            {
                Directory.Delete(downloadCacheDir, recursive: true);
            }

            InstallUninstaller(plan.InstallPath);

            // Keep an existing rule on the install's current ports (adding the sign-in ports older
            // installs lack); never add one repair wasn't asked for.
            string? warning = null;
            if (await FirewallRule.ExistsAsync(FirewallRule.AppRuleName, cancellationToken).ConfigureAwait(false))
            {
                warning = await ApplyFirewallAsync(true, NetworkPorts(plan.InstallPath), progress, cancellationToken)
                    .ConfigureAwait(false);
            }
            await AvoidFirewallQuestionsAsync(plan.Mode, plan.InstallPath, cancellationToken).ConfigureAwait(false);

            progress.Report(new InstallStepProgress("Finishing up", 1.0, null));
            return new InstallResult(
                true, null, Path.Combine(plan.InstallPath, "RFQ_Application.exe"), DesktopAppPath: repairedDesktopApp,
                Warning: Warnings(trustWarning, warning));
        }
        catch (OperationCanceledException)
        {
            return new InstallResult(false, "Repair was cancelled.", null);
        }
        catch (Exception ex)
        {
            return new InstallResult(false, FormatFailure(ex), null, ex);
        }
    }

    private static string? Warnings(params string?[] warnings) =>
        string.Join(Environment.NewLine + Environment.NewLine, warnings.Where(warning => warning is not null)) is { Length: > 0 } all
            ? all
            : null;

    private static string DownloadCacheDir => Path.Combine(Path.GetTempPath(), "RfqInstallerDownloads");

    // All destinations share the same Windows services. Hold the named handle across awaits
    // without taking thread-affine mutex ownership. Windows closes it if Setup exits.
    internal static Mutex AcquireSetupLock()
    {
        var handle = new Mutex(false, @"Global\Scint.RfqInstaller.Setup", out var created);
        if (created)
            return handle;

        handle.Dispose();
        throw new InvalidOperationException("Another RFQ setup is running. Wait for it to finish, then retry.");
    }

    private void InstallUninstaller(string installPath)
    {
        if (_bundledUninstallerPath is null || !File.Exists(_bundledUninstallerPath))
        {
            return;
        }

        File.Copy(_bundledUninstallerPath, Path.Combine(installPath, "RfqInstaller.Uninstall.exe"), overwrite: true);
        var version = ExistingInstallDetector.ReadInstalledVersion(installPath) ?? "1.0.0";
        UninstallRegistration.Register(installPath, version);
    }

    private static string FormatFailure(Exception exception)
    {
        if (exception is BrokerClientException or ServiceStartException)
        {
            // Already written for the person installing; a service's full report goes to the log.
            return exception.Message;
        }

        var root = exception;
        while (root.InnerException is not null)
        {
            root = root.InnerException;
        }

        return root == exception
            ? $"{exception.GetType().Name}: {exception.Message}"
            : $"{exception.GetType().Name}: {exception.Message}{Environment.NewLine}{root.GetType().Name}: {root.Message}";
    }

    private async Task<PostgresProvisioner> PrepareDatabaseAsync(LicenseBrokerClient broker, string installPath,
        string? existingPassword, IProgress<InstallStepProgress> progress, CancellationToken token)
    {
        var provisioner = new PostgresProvisioner(_downloader);
        if (!File.Exists(Path.Combine(installPath, "pgsql", "bin", "postgres.exe")))
        {
            progress.Report(new InstallStepProgress("Preparing the PostgreSQL engine", 0.06, null));
            SignedArtifact? binaries = null;
            if (string.IsNullOrWhiteSpace(PostgresBinariesConfig.DownloadUrl))
            {
                var signed = await broker.SignRuntimeAssetsAsync([PostgresBinariesConfig.RuntimeAssetId], token).ConfigureAwait(false);
                binaries = signed.Artifacts.Single();
            }
            await provisioner.EnsureBinariesAsync(installPath, null, token, binaries).ConfigureAwait(false);
        }
        if (existingPassword is not null)
        {
            progress.Report(new InstallStepProgress("Checking the existing database password", 0.08, null));
            await provisioner.VerifyExistingPasswordAsync(installPath, existingPassword, token).ConfigureAwait(false);
        }
        return provisioner;
    }

    internal async Task DownloadAndExtractComponentsAsync(
        SignedWindowsRelease release,
        string downloadCacheDir,
        string installPath,
        IProgress<InstallStepProgress> progress,
        CancellationToken cancellationToken,
        bool discardMultipartParts = false)
    {
        var metadataById = release.Release.Artifacts.ToDictionary(
            artifact => artifact.ArtifactId,
            StringComparer.Ordinal);
        var downloaded = new List<string>();
        for (var i = 0; i < release.Artifacts.Count; i++)
        {
            var signed = release.Artifacts[i];
            if (!metadataById.TryGetValue(signed.ArtifactId, out var metadata))
            {
                throw new InvalidDataException($"Signed artifact '{signed.ArtifactId}' is absent from the release catalog.");
            }
            if (signed.Size != metadata.Size ||
                !string.Equals(signed.Sha256, metadata.Sha256, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Signed artifact '{signed.ArtifactId}' does not match the release catalog.");
            }
            var fileName = Path.GetFileName(metadata.Name);
            if (!string.Equals(fileName, metadata.Name, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(fileName))
            {
                throw new InvalidDataException($"Release artifact '{signed.ArtifactId}' has an unsafe filename.");
            }
            var destination = Path.Combine(downloadCacheDir, fileName);

            var artifactIndex = i;
            var dlProgress = new Progress<DownloadProgress>(p =>
            {
                // Reserve 35-40% for staging/extraction so progress never intentionally moves
                // backwards after the final download callback.
                var fraction = 0.1 + 0.25 * (artifactIndex + (p.TotalBytes is > 0 ? (double)p.BytesReceived / p.TotalBytes.Value : 0)) /
                    Math.Max(1, release.Artifacts.Count);
                progress.Report(new InstallStepProgress("Downloading application components", fraction, fileName));
            });

            await _downloader.DownloadAsync(
                    signed.Url,
                    destination,
                    signed.Size,
                    dlProgress,
                    cancellationToken,
                    expectedSha256: signed.Sha256)
                .ConfigureAwait(false);
            downloaded.Add(destination);
        }

        var archivesToExtract = new List<string>();

        foreach (var (archivePath, parts) in MultipartArchives(downloaded))
        {
            await using (var output = new FileStream(
                             archivePath,
                             FileMode.Create,
                             FileAccess.Write,
                             FileShare.None,
                             1 << 20,
                             useAsync: true))
            {
                foreach (var partPath in parts)
                {
                    await using var input = new FileStream(
                        partPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        1 << 20,
                        useAsync: true);
                    await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                }
            }
            if (discardMultipartParts)
            {
                // Repair deliberately starts with an empty cache. Once the verified
                // segments have been joined, retaining both copies wastes several GB
                // while the existing application and new staging tree also occupy disk.
                foreach (var partPath in parts)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Delete(partPath);
                }
            }
            archivesToExtract.Add(archivePath);
        }

        archivesToExtract.AddRange(downloaded.Where(path => path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)));
        var stagingRoot = CreateStagingRoot(installPath);
        try
        {
            StageRelease(archivesToExtract, release.Release.Artifacts, downloaded, stagingRoot, progress, cancellationToken);
            await EnsureInstallFilesUnlockedAsync(installPath, progress, cancellationToken).ConfigureAwait(false);
            progress.Report(new InstallStepProgress("Installing application files", 0.39, null));
            MoveDirectoryContents(stagingRoot, installPath, cancellationToken);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(stagingRoot)!, recursive: true);
        }
    }

    // A missing first part must fail even when a different component is a complete ZIP.
    internal static IEnumerable<(string Archive, string[] Parts)> MultipartArchives(IReadOnlyList<string> downloads)
    {
        var groups = downloads
            .Where(path => Path.GetExtension(path).StartsWith(".part", StringComparison.OrdinalIgnoreCase))
            .GroupBy(path => Path.ChangeExtension(path, null)!, StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups.Where(group => group.Key.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
        {
            if (downloads.Contains(group.Key, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Archive '{Path.GetFileName(group.Key)}' is listed both whole and in parts.");
            }

            var parts = new string[group.Count()];
            foreach (var path in group)
            {
                var suffix = Path.GetExtension(path)[".part".Length..];
                if (!int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
                    suffix.StartsWith('0') || number < 1 || number > parts.Length || parts[number - 1] is not null)
                {
                    throw new InvalidDataException($"Archive '{Path.GetFileName(group.Key)}' has missing or malformed parts.");
                }
                parts[number - 1] = path;
            }
            yield return (group.Key, parts);
        }
    }

    internal void StageRelease(
        IReadOnlyList<string> archives, IReadOnlyList<ReleaseArtifact> artifacts, IReadOnlyList<string> downloaded,
        string stagingRoot, IProgress<InstallStepProgress> progress, CancellationToken cancellationToken)
    {
        foreach (var archive in archives)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress.Report(new InstallStepProgress("Extracting application files", 0.36, Path.GetFileName(archive)));
            ZipExtractor.Extract(archive, stagingRoot, progress: null, cancellationToken);
        }

        var app = new FileInfo(Path.Combine(stagingRoot, "RFQ_Application.exe"));
        if (!app.Exists || app.Length == 0)
        {
            throw new InvalidDataException("The Windows release is missing the RFQ Application executable or it is empty.");
        }

        // These files belong to the installation. A packaging error must not replace them on repair.
        string[] reservedPaths = [
            ".env", "pgdata", "cert.pem", "key.pem", "user_config.yaml",
            Path.Combine("backend", "main", "user_config.yaml"), StagingFolderName,
        ];
        foreach (var reserved in reservedPaths)
        {
            if (Path.Exists(Path.Combine(stagingRoot, reserved)))
            {
                throw new InvalidDataException($"The Windows release contains the reserved install path '{reserved}'.");
            }
        }

        var manifest = downloaded.FirstOrDefault(path =>
            string.Equals(Path.GetFileName(path), "manifest.json", StringComparison.OrdinalIgnoreCase));
        if (manifest is not null)
        {
            File.Copy(manifest, Path.Combine(stagingRoot, "local_manifest.json"), overwrite: true);
        }
        File.Copy(_bundledNssmPath, Path.Combine(stagingRoot, "nssm.exe"), overwrite: true);
        var updater = new FileInfo(Path.Combine(stagingRoot, ReleaseUpdaterArtifact.InstalledFileName));
        InstallUpdaterFromRelease(artifacts, downloaded, stagingRoot, updater.Exists && updater.Length > 0);
    }

    internal static void InstallUpdaterFromRelease(
        IEnumerable<ReleaseArtifact> catalogArtifacts,
        IEnumerable<string> downloadedPaths,
        string installPath,
        bool verifiedArchiveContainsUpdater = false)
    {
        var updaterArtifact = ReleaseUpdaterArtifact.Select(catalogArtifacts);
        if (updaterArtifact is null)
        {
            // Older signed releases bundle the updater inside an application ZIP.
            // Only accept one found in this release's fresh extraction staging tree;
            // an executable left in an existing install is not release verification.
            if (verifiedArchiveContainsUpdater && File.Exists(Path.Combine(installPath, ReleaseUpdaterArtifact.InstalledFileName)))
                return;
            throw new InvalidDataException(
                "The Windows release catalog does not include a windows updater executable. " +
                "Publish the current windows_updater release artifact into this channel's catalog.");
        }

        var downloadedName = ReleaseUpdaterArtifact.DownloadedFileName(updaterArtifact);
        var updaterDownload = downloadedPaths.FirstOrDefault(path =>
            string.Equals(Path.GetFileName(path), downloadedName, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(updaterDownload) || !File.Exists(updaterDownload))
        {
            throw new InvalidDataException(
                $"The signed updater artifact '{updaterArtifact.ArtifactId}' was not downloaded.");
        }

        File.Copy(
            updaterDownload,
            Path.Combine(installPath, ReleaseUpdaterArtifact.InstalledFileName),
            overwrite: true);
    }

    internal const string StagingFolderName = ".install-staging";

    /// <summary>
    /// Unpacks inside the install folder, not the user's temp folder. A moved file keeps the
    /// permissions it was created with, so files unpacked in the user's temp folder arrived open
    /// only to that user, SYSTEM and Administrators: a service running as Network Service could
    /// not launch the app ("CreateProcess() failed: Access is denied"). Created here, they take
    /// the install folder's permissions, and a later grant on the install folder reaches them.
    /// </summary>
    internal static string CreateStagingRoot(string installPath)
    {
        var stagingParent = Path.Combine(installPath, StagingFolderName);
        if (Directory.Exists(stagingParent))
        {
            // Left by an install that was interrupted; nothing else writes here.
            Directory.Delete(stagingParent, recursive: true);
        }

        var stagingRoot = Path.Combine(stagingParent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingRoot);
        return stagingRoot;
    }

    internal static void MoveDirectoryContents(
        string sourceDirectory,
        string destinationDirectory,
        CancellationToken cancellationToken)
    {
        foreach (var directory in Directory.EnumerateDirectories(
                     sourceDirectory,
                     "*",
                     SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = Path.GetRelativePath(sourceDirectory, directory);
            Directory.CreateDirectory(Path.Combine(destinationDirectory, relativePath));
        }

        foreach (var file in Directory.EnumerateFiles(
                     sourceDirectory,
                     "*",
                     SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = Path.GetRelativePath(sourceDirectory, file);
            var destinationPath = Path.Combine(destinationDirectory, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            // Same-volume moves reuse the verified staged file instead of allocating
            // a second complete application tree. File.Move also supports a destination
            // on another volume, where it copies and removes the source after success.
            // The moved file keeps its permissions: see CreateStagingRoot.
            File.Move(file, destinationPath, overwrite: true);
        }
    }

    private async Task EnsureInstallFilesUnlockedAsync(
        string installPath,
        IProgress<InstallStepProgress> progress,
        CancellationToken cancellationToken)
    {
        var nssm = File.Exists(_bundledNssmPath)
            ? new NssmServiceManager(_bundledNssmPath)
            : new NssmServiceManager("nssm.exe");
        progress.Report(new InstallStepProgress("Stopping existing RFQ services", 0.38, null));
        await nssm.StopIfExistsAsync(AppServiceName, cancellationToken).ConfigureAwait(false);
        await nssm.StopIfExistsAsync(UpdaterServiceName, cancellationToken).ConfigureAwait(false);
        await nssm.StopIfExistsAsync(PostgresProvisioner.ServiceName, cancellationToken).ConfigureAwait(false);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var running = InstallDirectoryProcesses.Find(installPath);
            if (running.Count == 0)
            {
                return;
            }

            progress.Report(new InstallStepProgress(
                "Waiting for running programs to close",
                0.38,
                string.Join(", ", running.Select(process => process.Name).Distinct(StringComparer.OrdinalIgnoreCase))));

            if (_interaction is null)
            {
                InstallDirectoryProcesses.Stop(running);
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                running = InstallDirectoryProcesses.Find(installPath);
                if (running.Count > 0)
                {
                    throw new IOException(
                        "The install folder is still in use by: " +
                        string.Join(", ", running.Select(process => $"{process.Name} ({process.Id})")) +
                        ". Close RFQ Application and try again.");
                }

                return;
            }

            var confirmed = await _interaction.ConfirmStopRunningProcessesAsync(running, cancellationToken)
                .ConfigureAwait(false);
            if (!confirmed)
            {
                throw new OperationCanceledException("Installation was cancelled because running programs were not closed.");
            }

            InstallDirectoryProcesses.Stop(running);
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        }
    }

    private static void ConfigureApplication(
        InstallPlan plan,
        WindowsRelease release,
        LocalLicenseCheck license,
        int dbPort,
        string superUserPassword,
        string appUserPassword,
        string settingsPassword)
    {
        var encryptionKey = plan.AutoGenerateEncryptionKey
            ? Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            : plan.CustomEncryptionKey ?? string.Empty;

        // Explicit customer choice, applies to all three passwords. Credential Manager only
        // actually works when the service runs as Current User — for Network Service/Local System
        // it silently can't be read back at runtime, so fall back to .env in that combination
        // rather than producing an install that looks configured but isn't (the wizard's Advanced
        // page already warns about this combination before install starts).
        var envValues = new Dictionary<string, string>
        {
            ["LICENSE_KEY"] = plan.LicenseKey,
            ["RFQ_LICENSE_BROKER_URL"] = plan.BrokerUrl,
            ["RFQ_UPDATER_SOURCE"] = "aws",
            ["RFQ_RUNTIME_ASSET_MODE"] = "broker",
            // Older app builds only read AZURE_CONFIG_ENCRYPTION_KEY. Write both to the same
            // value so a leftover RFQ_ placeholder in env.template cannot shadow the real key.
            ["AZURE_CONFIG_ENCRYPTION_KEY"] = encryptionKey,
            ["RFQ_CONFIG_ENCRYPTION_KEY"] = encryptionKey,
            ["SERVER_URL"] = plan.ServerUrl,
            ["RFQ_UPDATE_CHANNEL"] = release.Channel,
            ["WINDOWS"] = "true",
            ["LOCAL_DATABASE"] = "1",
            ["CONTAINER"] = "0",
            // The private Postgres instance runs on its own port (PostgresBinariesConfig.DefaultPort),
            // deliberately not 5432 — the app's own default (backend/config/database.py) is 5432, so
            // this must always be written or the app connects to nothing.
            ["DB_PORT"] = dbPort.ToString(),
            ["MODEL_PATH"] = ModelPath(plan),
        };

        envValues["SQL_SUPER_USER"] = StoreCredentialOrUsePlaintext(
            plan, "RFQApplication_SQL_SUPER_USER", "postgres", superUserPassword);
        envValues["RFQ_USER_PASSWORD"] = StoreCredentialOrUsePlaintext(
            plan, "RFQApplication_RFQ_USER_PASSWORD", DatabaseSetup.AppUserName, appUserPassword);
        envValues["SETTINGS_PASSWORD"] = StoreCredentialOrUsePlaintext(
            plan, "RFQApplication_SETTINGS_PASSWORD", "rfq_app", settingsPassword);

        EnvFileWriter.Upsert(plan.InstallPath, envValues);

        UserConfigWriter.WriteLicense(
            plan.InstallPath,
            plan.LicenseKey,
            license.CustomerId,
            license.Features,
            license.Limits);
    }

    private static void PersistSuperUserPasswordForRecovery(InstallPlan plan, string password)
    {
        var storedValue = StoreCredentialOrUsePlaintext(
            plan,
            "RFQApplication_SQL_SUPER_USER",
            "postgres",
            password);
        EnvFileWriter.Upsert(
            plan.InstallPath,
            new Dictionary<string, string> { ["SQL_SUPER_USER"] = storedValue });
    }

    private static string StoreCredentialOrUsePlaintext(
        InstallPlan plan,
        string targetName,
        string userName,
        string password)
    {
        return UsesCredentialManager(plan) &&
               CredentialManagerWriter.TryWrite(targetName, userName, password)
            ? CredentialManagerWriter.Sentinel
            : password;
    }

    /// <summary>
    /// Credential Manager entries belong to the account that writes them, and only that account can
    /// read them back. Setup writes them as itself, so they're only usable when the RFQ services run
    /// as that same account. When another account approved the administrator prompt (Setup runs as
    /// it) but the service runs as the signed-in user, the service could never read its own
    /// passwords: they go in .env instead.
    /// </summary>
    internal static bool UsesCredentialManager(InstallPlan plan) =>
        UsesCredentialManager(plan, AccountIdentity.CurrentSid(), plan.Mode == InstallMode.Standalone
            ? SignedInSid(plan) : AccountIdentity.TryResolve(ServiceAccountName(plan)));

    internal static bool UsesCredentialManager(InstallPlan plan, SecurityIdentifier setupAccount, SecurityIdentifier? serviceAccount) =>
        plan.UseCredentialManager &&
        (plan.Mode == InstallMode.Standalone || plan.ServiceAccount == ServiceAccountKind.CurrentUser) &&
        serviceAccount is not null &&
        serviceAccount.Equals(setupAccount);

    private static string ServiceAccountName(InstallPlan plan) =>
        plan.ServiceAccountName ?? $"{Environment.UserDomainName}\\{Environment.UserName}";

    private static SecurityIdentifier SignedInSid(InstallPlan plan) => SignedInSid(plan.SignedInUserSid);

    private static SecurityIdentifier SignedInSid(string? signedInUserSid) =>
        signedInUserSid is { Length: > 0 } sid ? new SecurityIdentifier(sid) : AccountIdentity.CurrentSid();

    /// <summary>
    /// The account the app runs as writes its logs, data and updates in the install folder. Under
    /// Program Files only administrators can write, and a service doesn't run with administrator
    /// rights unless its account is one.
    /// </summary>
    private static void GrantAppAccess(string installPath, SecurityIdentifier? account)
    {
        if (account is null || account.Equals(AccountIdentity.LocalSystem))
        {
            return;
        }

        FolderAccess.Grant(installPath, FileSystemRights.Modify, new[] { account });
        GrantLicenseAccess(account, WindowsDpapiCredentialStore.DefaultFolder);
    }

    /// <summary>
    /// The app locks and rewrites the device activation each time it contacts the license server.
    /// Setup creates that folder as an administrator, and Windows lets other accounts only read the
    /// files in it: without this, an app that runs without administrator rights can't check its
    /// license or find updates.
    /// </summary>
    internal static void GrantLicenseAccess(SecurityIdentifier? account, string licenseFolder)
    {
        if (account is null || account.Equals(AccountIdentity.LocalSystem))
        {
            return;
        }

        Directory.CreateDirectory(licenseFolder);
        FolderAccess.Grant(licenseFolder, FileSystemRights.Modify, new[] { account });
    }

    /// <summary>The accounts an existing install runs as: its services' accounts, or the signed-in user when standalone.</summary>
    internal static IReadOnlyList<SecurityIdentifier> RepairedAppAccounts(
        RepairPlan plan, Func<string, string?> readServiceAccount) =>
        plan.Mode == InstallMode.Standalone
            ? [SignedInSid(plan.SignedInUserSid)]
            : new[] { AppServiceName, UpdaterServiceName }
                .Select(service => AccountIdentity.TryResolve(readServiceAccount(service)))
                .OfType<SecurityIdentifier>()
                .Distinct()
                .ToList();

    private async Task RegisterServicesAsync(InstallPlan plan, string mainExePath, CancellationToken cancellationToken)
    {
        var nssm = new NssmServiceManager(Path.Combine(plan.InstallPath, "nssm.exe"));
        var logsDir = Path.Combine(plan.InstallPath, "logs");
        Directory.CreateDirectory(logsDir);

        string? currentUserAccount = null;
        if (plan.ServiceAccount == ServiceAccountKind.CurrentUser)
        {
            currentUserAccount = ServiceAccountName(plan);
            ServiceLogonRight.TryGrant(currentUserAccount);
        }

        var serviceAccount = plan.ServiceAccount switch
        {
            ServiceAccountKind.CurrentUser => AccountIdentity.TryResolve(currentUserAccount),
            ServiceAccountKind.NetworkService => AccountIdentity.NetworkService,
            _ => null,
        };
        GrantAppAccess(plan.InstallPath, serviceAccount);
        PrepareModelFolder(plan, serviceAccount);

        await nssm.InstallOrReplaceAsync(
            AppServiceName,
            "RFQ Application Service",
            "Runs the RFQ Automation application.",
            mainExePath,
            plan.InstallPath,
            appParameters: null,
            Path.Combine(logsDir, "RFQapplication_stdout.log"),
            Path.Combine(logsDir, "RFQapplication_stderr.log"),
            plan.ServiceAccount,
            currentUserAccount,
            plan.ServiceAccountPassword,
            cancellationToken).ConfigureAwait(false);

        await nssm.InstallOrReplaceAsync(
            UpdaterServiceName,
            "RFQ Updater Service",
            "Checks for and applies RFQ Application updates.",
            Path.Combine(plan.InstallPath, "windows_updater.exe"),
            plan.InstallPath,
            appParameters: "--service",
            Path.Combine(logsDir, "RFQUpdaterService_stdout.log"),
            Path.Combine(logsDir, "RFQUpdaterService_stderr.log"),
            plan.ServiceAccount,
            currentUserAccount,
            plan.ServiceAccountPassword,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Where the app keeps its AI models. A service running as the installing user uses that
    /// user's folder, as before; any other account gets a machine folder it can write to.
    /// </summary>
    internal static string ModelPath(InstallPlan plan) =>
        UsesMachineModelFolder(plan) ? DefaultPaths.MachineModelPath() : DefaultPaths.DefaultModelPath();

    private static bool UsesMachineModelFolder(InstallPlan plan) =>
        plan.Mode == InstallMode.WindowsService && plan.ServiceAccount != ServiceAccountKind.CurrentUser;

    /// <summary>
    /// Creates the machine model folder and lets the service account write to it: the app
    /// downloads models there as that account. Local System can already.
    /// </summary>
    internal static void PrepareModelFolder(InstallPlan plan, SecurityIdentifier? serviceAccount)
    {
        if (!UsesMachineModelFolder(plan))
        {
            return;
        }

        var path = ModelPath(plan);
        Directory.CreateDirectory(path);
        if (serviceAccount is not null && !serviceAccount.Equals(AccountIdentity.LocalSystem))
        {
            FolderAccess.Grant(path, FileSystemRights.Modify, new[] { serviceAccount });
        }
    }

    private static void CreateDesktopShortcut(string mainExePath, string installPath, string? desktopDirectory)
    {
        var shortcutPath = DesktopAppSetup.DesktopShortcutPath(DesktopAppSetup.LegacyShortcutName, desktopDirectory);
        ShellShortcut.Create(shortcutPath, mainExePath, installPath, mainExePath, "RFQ Application");
    }
}
