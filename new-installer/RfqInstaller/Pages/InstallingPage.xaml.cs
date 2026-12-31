using System.IO;
using System.Windows;
using System.Windows.Controls;
using RfqInstaller.Core.Licensing;
using RfqInstaller.Core.Models;
using RfqInstaller.Core.Orchestration;
using RfqInstaller.Dialogs;
using RfqInstaller.Logging;
using RfqInstaller.Models;
using CoreServiceAccountKind = RfqInstaller.Core.Models.ServiceAccountKind;
using CoreInstallMode = RfqInstaller.Core.Models.InstallMode;

namespace RfqInstaller.Pages;

/// <summary>
/// Purely the real install work — the Windows-account credential (when needed) is obtained
/// earlier by ServiceAccountConfirmPage, a real wizard step of its own, so this page can assume it
/// already has everything it needs and never has to distinguish "need different input" from
/// "something actually broke."
/// </summary>
public partial class InstallingPage : UserControl
{
    private readonly WizardState _state;
    private readonly Action _onSuccess;
    private readonly Action<WizardStep> _onNavigateTo;
    private CancellationTokenSource? _cts;
    private bool _started;

    /// <summary>What this run is called in the installer log.</summary>
    private string RunName => _state.Repair ? "repair" : "install";

    public InstallingPage(WizardState state, Action onSuccess, Action<WizardStep> onNavigateTo)
    {
        InitializeComponent();
        _state = state;
        _onSuccess = onSuccess;
        _onNavigateTo = onNavigateTo;

        if (_state.Repair)
        {
            ProgressTitle.Text = "Repairing RFQ Application";
            ProgressSubtitle.Text = "Please wait while setup replaces the application files and starts RFQ Application again. Your database and settings are kept. This may take a few minutes.";
            ErrorTitle.Text = "Repair failed";
        }
    }

    private async void InstallingPage_Loaded(object sender, RoutedEventArgs e)
    {
        if (_started)
        {
            return;
        }

        _started = true;
        await RunInstallAsync();
    }

    private async Task RunInstallAsync()
    {
        ProgressPanel.Visibility = Visibility.Visible;
        ErrorPanel.Visibility = Visibility.Collapsed;
        Progress.Value = 0;
        PercentText.Text = "0%";
        CurrentStepText.Text = "Starting...";
        DetailText.Text = string.Empty;

        _cts = new CancellationTokenSource();

        var progress = new Progress<InstallStepProgress>(p =>
        {
            var reportedPercent = Math.Clamp(p.FractionComplete * 100, 0, 100);
            // Progress<T> callbacks are posted asynchronously. A callback from an earlier stage
            // can therefore arrive after a later one; discard it instead of moving the UI back.
            if (reportedPercent < Progress.Value)
            {
                return;
            }

            Progress.Value = reportedPercent;
            PercentText.Text = $"{(int)Math.Round(reportedPercent)}%";
            CurrentStepText.Text = p.StepName;
            DetailText.Text = p.Detail ?? string.Empty;
        });

        InstallerLog.Write($"{RunName} started", extra:
            $"install path {_state.InstallPath}, mode {_state.Mode}" +
            (_state.Repair ? $", installed version {_state.ExistingVersion ?? "unknown"}" : ""));

        InstallResult result;
        try
        {
            using var tools = new BundledTools();
            tools.Extract();
            var orchestrator = new InstallOrchestrator(
                tools.NssmPath, tools.UninstallerPath, interaction: new WpfInstallInteraction());
            result = _state.Repair
                ? await orchestrator.RepairAsync(BuildRepairPlan(), progress, _cts.Token)
                : await orchestrator.RunAsync(BuildInstallPlan(), progress, _cts.Token);
        }
        catch (Exception ex)
        {
            var logPath = InstallerLog.Write($"{RunName} failed", ex);
            result = new InstallResult(
                false,
                $"{InstallerLog.FormatUserDetail(ex)}{Environment.NewLine}{Environment.NewLine}Details were saved to:{Environment.NewLine}{logPath}",
                null);
        }

        if (result.Success)
        {
            InstallerLog.Write($"{RunName} finished", extra:
                $"installed version {ExistingInstallDetector.ReadInstalledVersion(_state.InstallPath) ?? "unknown"}" +
                (result.Warning is { } warning ? $"{Environment.NewLine}Warning: {warning}" : ""));
            _state.ResolvedMainExecutablePath = result.MainExecutablePath;
            _state.DesktopAppPath = result.DesktopAppPath;
            _state.InstallWarning = result.Warning;
            _state.InstallErrorMessage = null;
            _onSuccess();
        }
        else
        {
            FailInstall(
                result.ErrorMessage ?? "An unknown error occurred during installation.",
                result.Cause);
        }
    }

    private void FailInstall(string message, Exception? cause = null)
    {
        if (!message.Contains(InstallerLog.LogPath, StringComparison.OrdinalIgnoreCase))
        {
            InstallerLog.Write($"{RunName} failed", cause, extra: message);
        }

        _state.InstallErrorMessage = message;
        ProgressPanel.Visibility = Visibility.Collapsed;
        DiagnosticsStatus.Visibility = Visibility.Collapsed;
        // Always say where the details are; support asks for this log first.
        ErrorText.Text = message.Contains(InstallerLog.LogPath, StringComparison.OrdinalIgnoreCase)
            ? message
            : $"{message}{Environment.NewLine}{Environment.NewLine}Details were saved to:{Environment.NewLine}{InstallerLog.LogPath}";
        ErrorPanel.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(() =>
        {
            RetryButton.Focus();
            RetryButton.BringIntoView();
        });
    }

    private RepairPlan BuildRepairPlan() => new()
    {
        InstallPath = _state.InstallPath,
        Mode = _state.Mode == Models.InstallMode.WindowsService ? CoreInstallMode.WindowsService : CoreInstallMode.Standalone,
        RepairDatabase = _state.RepairDatabase,
        CleanupAfterInstall = _state.CleanupAfterInstall,
        SignedInUserSid = _state.SignedInUserSid,
        SignedInUserDesktop = _state.SignedInUserDesktop,
    };

    private InstallPlan BuildInstallPlan() => new()
    {
        LicenseKey = _state.LicenseKey,
        Mode = _state.Mode == Models.InstallMode.WindowsService ? CoreInstallMode.WindowsService : CoreInstallMode.Standalone,
        InstallPath = _state.InstallPath,
        CreateDesktopShortcut = _state.CreateDesktopShortcut,
        LaunchAfterFinish = _state.LaunchAfterFinish,
        CleanReinstall = _state.CleanReinstall,
        CleanupAfterInstall = _state.CleanupAfterInstall,
        SettingsPassword = _state.SettingsPassword,
        ServerUrl = _state.ServerUrl,
        AllowNetworkAccess = _state.AllowNetworkAccess,
        AutoGenerateEncryptionKey = _state.AutoGenerateEncryptionKey,
        CustomEncryptionKey = string.IsNullOrWhiteSpace(_state.CustomEncryptionKey) ? null : _state.CustomEncryptionKey,
        AutoGeneratePostgresPasswords = _state.AutoGeneratePostgresPasswords,
        CustomSqlSuperUserPassword = string.IsNullOrWhiteSpace(_state.CustomSqlSuperUserPassword)
            ? null
            : _state.CustomSqlSuperUserPassword,
        CustomRfqUserPassword = string.IsNullOrWhiteSpace(_state.CustomRfqUserPassword)
            ? null
            : _state.CustomRfqUserPassword,
        UseCredentialManager = _state.UseCredentialManager,
        ServiceAccount = _state.ServiceAccount switch
        {
            Models.ServiceAccountKind.NetworkService => CoreServiceAccountKind.NetworkService,
            Models.ServiceAccountKind.CurrentUser => CoreServiceAccountKind.CurrentUser,
            _ => CoreServiceAccountKind.LocalSystem,
        },
        ServiceAccountName = string.IsNullOrEmpty(_state.ServiceAccountName) ? null : _state.ServiceAccountName,
        ServiceAccountPassword = string.IsNullOrEmpty(_state.ServiceAccountPassword) ? null : _state.ServiceAccountPassword,
        SignedInUserSid = _state.SignedInUserSid,
        SignedInUserDesktop = _state.SignedInUserDesktop,
    };

    private async void RetryButton_Click(object sender, RoutedEventArgs e)
    {
        // Repair reads the license from .env and reports a bad one as its failure message;
        // there is no license page in the repair flow to send the admin back to.
        if (_state.Repair)
        {
            await RunInstallAsync();
            return;
        }

        var licenseCheck = LocalLicenseValidator.Validate(_state.LicenseKey);
        if (!licenseCheck.SignatureValid || licenseCheck.Expired)
        {
            _onNavigateTo(WizardStep.License);
            return;
        }

        await RunInstallAsync();
    }

    private void BackToReviewButton_Click(object sender, RoutedEventArgs e) => _onNavigateTo(WizardStep.ReadyToInstall);

    private async void CopyDiagnostics_Click(object sender, RoutedEventArgs e) =>
        await DiagnosticsCopier.CopyAsync(_state, DiagnosticsStatus, _state.InstallErrorMessage);
}
