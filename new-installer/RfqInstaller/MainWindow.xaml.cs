using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using RfqInstaller.Core.Elevation;
using RfqInstaller.Core.Orchestration;
using RfqInstaller.Core.Security;
using RfqInstaller.Debug;
using RfqInstaller.Dialogs;
using RfqInstaller.Logging;
using RfqInstaller.Models;
using RfqInstaller.Pages;

namespace RfqInstaller;

public partial class MainWindow : Window
{
    private static readonly string[] RailTitles =
    {
        "Welcome",
        "License Key",
        "Setup Options",
        "Security",
        "Advanced",
        "Ready to Install",
        "Installing",
        "Finish"
    };

    private static readonly string[] RepairRailTitles =
    {
        "Welcome",
        "Ready to Repair",
        "Repairing",
        "Finish"
    };

    private readonly WizardState _state = new();
    private readonly ExistingInstallation? _existingInstall;
    private WizardStep _current = WizardStep.Welcome;
    private bool _fatalReported;
    private bool _forceClose;
    private string? _elevationReadySignalPath;

    public MainWindow()
    {
        InitializeComponent();

        if (InstallerDebug.Enabled)
        {
            DebugBadge.Visibility = Visibility.Visible;
        }

        // Detected in the elevated relaunch too, so going Back to Welcome still offers Repair.
        _existingInstall = DetectExistingInstall();

        if (TryLoadResumeState(out var resumed, out var resumeStep, out var readySignalPath))
        {
            _state = resumed!;
            _elevationReadySignalPath = readySignalPath;
            ContentRendered += SignalElevationReady;
            RememberSignedInUser();
            ContentRendered += WarnIfSetupRunsAsAnotherAccount;
            GoTo(resumeStep);
        }
        else
        {
            if (_existingInstall is not null)
            {
                _state.UseExistingInstall(_existingInstall, repair: true);
            }

            RememberSignedInUser();
            ContentRendered += WarnIfSetupRunsAsAnotherAccount;
            GoTo(WizardStep.Welcome);
        }
    }

    private void RememberSignedInUser()
    {
        if (!string.IsNullOrWhiteSpace(_state.SignedInUserSid))
        {
            return; // From the unelevated window, which ran as the signed-in user.
        }

        try
        {
            var account = SignedInUser.Detect();
            _state.SignedInUserSid = account.Sid;
            _state.SignedInUserName = account.Name;
            _state.SignedInUserDesktop = account.DesktopDirectory;
        }
        catch (Exception ex)
        {
            InstallerLog.Write("detecting the signed-in Windows account", ex);
        }
    }

    /// <summary>
    /// A standard user can start Setup and have another account approve the administrator prompt.
    /// Setup then runs as that account, which changes where things end up, so say so before
    /// anything happens, and suggest the simpler alternative.
    /// </summary>
    private void WarnIfSetupRunsAsAnotherAccount(object? sender, EventArgs e)
    {
        ContentRendered -= WarnIfSetupRunsAsAnotherAccount;
        if (_state.OtherSetupAccountAccepted || SignedInUser.IsSetupAccount(_state.SignedInUserSid))
        {
            return;
        }

        var setupAccount = AccountIdentity.CurrentName();
        var signedIn = _state.SignedInUserName ?? "another account";
        InstallerLog.Write("Setup runs as another account", extra: $"Setup account: {setupAccount}; signed in: {signedIn}");
        var proceed = AppDialog.Confirm(
            this,
            "Setup is running as a different account",
            $"Windows approved Setup as {setupAccount}, but {signedIn} is signed in. Setup can continue as {setupAccount}:" +
            Environment.NewLine + Environment.NewLine +
            $"• The install folder and its database are set up by {setupAccount}. Setup gives the account RFQ Application runs as access to them." +
            Environment.NewLine +
            $"• Passwords are saved in the install's .env file instead of Windows Credential Manager, unless the RFQ service runs as {setupAccount}: each account's Credential Manager is private to it." +
            Environment.NewLine +
            $"• The desktop shortcut goes on {signedIn}'s desktop." +
            Environment.NewLine + Environment.NewLine +
            $"For the simplest setup, cancel, sign in to Windows as {setupAccount} (or make {signedIn} an administrator), and run Setup again.",
            confirmText: "Continue",
            dismissText: "Cancel");
        if (!proceed)
        {
            ForceClose();
            return;
        }

        _state.OtherSetupAccountAccepted = true;
    }

    private static ExistingInstallation? DetectExistingInstall()
    {
        try
        {
            return ExistingInstallDetector.Detect();
        }
        catch (Exception ex)
        {
            // Detection only decides whether Repair is offered; a fresh install still works without it.
            InstallerLog.Write("detecting an existing installation", ex);
            return null;
        }
    }

    private void SignalElevationReady(object? sender, EventArgs e)
    {
        ContentRendered -= SignalElevationReady;
        if (string.IsNullOrEmpty(_elevationReadySignalPath))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_elevationReadySignalPath)!);
            File.WriteAllText(_elevationReadySignalPath, "ready");
        }
        catch (Exception ex)
        {
            InstallerLog.Write("signaling elevated window ready", ex);
        }
    }

    /// <summary>
    /// If this process was relaunched elevated (see <see cref="HandleElevationIfNeeded"/>), the
    /// wizard state — and exactly which step to resume at — was handed off via a JSON file whose
    /// path is passed as <see cref="ElevationHandoff.ResumeArgument"/>.
    /// </summary>
    private static bool TryLoadResumeState(out WizardState? state, out WizardStep resumeStep, out string? readySignalPath)
    {
        state = null;
        resumeStep = WizardStep.Welcome;
        readySignalPath = null;

        var handoffPath = FindHandoffPath(Environment.GetCommandLineArgs());
        if (handoffPath is null)
        {
            return false;
        }

        try
        {
            var json = File.ReadAllText(handoffPath);
            var handoff = JsonSerializer.Deserialize<ElevationHandoff>(json);
            state = handoff?.State;
            resumeStep = handoff?.ResumeStep ?? WizardStep.Welcome;
            readySignalPath = handoff?.ReadySignalPath;
            File.Delete(handoffPath);
            return state is not null;
        }
        catch (Exception ex)
        {
            InstallerLog.Write("loading elevated resume state", ex, extra: handoffPath);
            return false;
        }
    }

    private static string? FindHandoffPath(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], ElevationHandoff.ResumeArgument, StringComparison.OrdinalIgnoreCase)
                && i + 1 < args.Length
                && File.Exists(args[i + 1]))
            {
                return args[i + 1];
            }

            if (File.Exists(args[i])
                && Path.GetFileName(args[i]).StartsWith("rfq-installer-state-", StringComparison.OrdinalIgnoreCase)
                && args[i].EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                return args[i];
            }
        }

        return null;
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 1)
        {
            DragMove();
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_forceClose || _current is WizardStep.Finish or WizardStep.Failed)
        {
            return;
        }

        if (!AppDialog.Confirm(
                this,
                "Exit setup?",
                _state.Repair
                    ? "Repair is not complete. If you exit now, RFQ Application will not be repaired."
                    : "Setup is not complete. If you exit now, RFQ Application will not be installed.",
                confirmText: "Exit",
                dismissText: "Cancel"))
        {
            e.Cancel = true;
        }
    }

    private void ForceClose()
    {
        _forceClose = true;
        Close();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            GoTo(GetPrevious(_current));
        }
        catch (Exception ex)
        {
            ReportFatalError(ex, $"going back from the {PageName(_current)}");
        }
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_current is WizardStep.Finish or WizardStep.Failed)
            {
                HandleFinish();
                return;
            }

            if (PageHost.Content is IWizardPage page && !page.Validate())
            {
                return;
            }

            // Both modes install the private PostgreSQL service, including standalone in
            // a user-writable folder. Ask before collecting passwords or activating a device.
            if ((_current == WizardStep.Welcome && _state.Repair) || _current == WizardStep.InstallMode)
            {
                var outcome = HandleElevationIfNeeded(GetNext(_current));
                if (outcome == ElevationOutcome.RelaunchedElevated) ForceClose();
                if (outcome != ElevationOutcome.NotNeeded) return;
            }

            GoTo(GetNext(_current));
        }
        catch (Exception ex)
        {
            ReportFatalError(ex, $"continuing from the {PageName(_current)}");
        }
    }

    private enum ElevationOutcome
    {
        NotNeeded,
        RelaunchedElevated,
        Declined,
    }

    private ElevationOutcome HandleElevationIfNeeded(WizardStep resumeStep)
    {
        if (ElevationHelper.IsElevated()) return ElevationOutcome.NotNeeded;

        if (!AppDialog.Confirm(
            this,
            "Administrator approval needed",
            _state.Repair
                ? "Repairing RFQ Application stops and restarts its services and replaces files in its install folder, which requires administrator approval. Windows will ask you to approve this now."
                : "Both installation modes register a Windows service for PostgreSQL. Windows will ask for administrator approval now.",
            confirmText: "Continue",
            dismissText: "Cancel",
            recommendConfirm: true))
        {
            return ElevationOutcome.Declined;
        }

        var handoffDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RFQ Application Setup");
        Directory.CreateDirectory(handoffDir);
        var id = Guid.NewGuid().ToString("N");
        var handoffPath = Path.Combine(handoffDir, $"rfq-installer-state-{id}.json");
        var readyPath = Path.Combine(handoffDir, $"rfq-installer-ready-{id}.signal");

        File.WriteAllText(handoffPath, JsonSerializer.Serialize(new ElevationHandoff
        {
            State = _state,
            ResumeStep = resumeStep,
            ReadySignalPath = readyPath,
        }));

        // Windows goes on handling this window's input while it asks. A second Enter would press Next
        // again and hold up the approved copy behind another question.
        IsEnabled = false;
        System.Diagnostics.Process? process;
        try
        {
            process = ElevationHelper.RelaunchElevated(new[] { ElevationHandoff.ResumeArgument, handoffPath });
        }
        finally
        {
            IsEnabled = true;
        }
        if (process is null)
        {
            TryDeleteQuietly(handoffPath);
            TryDeleteQuietly(readyPath);
            AppDialog.Inform(this, "Administrator approval required",
                _state.Repair
                    ? "Administrator approval wasn't given, so RFQ Application can't be repaired right now. Click Get Started to try again."
                    : "Administrator approval is required to install the database service. Click Next to try again.");
            return ElevationOutcome.Declined;
        }

        // Keep this window (and its dock icon) until the elevated window is actually on screen.
        // Closing immediately leaves a gap where the icon disappears and the new process looks
        // like a fresh launch. Unelevated code cannot WaitForInputIdle on an elevated process
        // (UIPI), so the new window writes a signal file instead.
        WaitForElevationReady(readyPath, process);
        return ElevationOutcome.RelaunchedElevated;
    }

    private static void WaitForElevationReady(string readyPath, System.Diagnostics.Process elevatedProcess)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(readyPath))
            {
                TryDeleteQuietly(readyPath);
                return;
            }

            try
            {
                if (elevatedProcess.HasExited)
                {
                    return;
                }
            }
            catch
            {
                // Elevated process handles are sometimes inaccessible; keep waiting on the file.
            }

            System.Threading.Thread.Sleep(100);
        }
    }

    private static void TryDeleteQuietly(string path)
    {
        try { File.Delete(path); } catch { /* best-effort */ }
    }

    private void HandleFinish()
    {
        if (_current != WizardStep.Failed
            && _state.LaunchAfterFinish && _state.DesktopAppPath is { } desktopApp && File.Exists(desktopApp))
        {
            // The Scint app finds (or starts) the server itself.
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(desktopApp) { UseShellExecute = true });
        }
        else if (_current != WizardStep.Failed
            && _state.LaunchAfterFinish && _state.Mode == InstallMode.Standalone && _state.ResolvedMainExecutablePath is { } exePath && File.Exists(exePath))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exePath) { UseShellExecute = true });
        }
        else if (_current != WizardStep.Failed
            && _state.LaunchAfterFinish && _state.Mode == InstallMode.WindowsService)
        {
            // The app listens on PORT (8000 by default), not on the bare SERVER_URL's 443.
            var address = Core.Orchestration.InstallOrchestrator.BrowserAddress(_state.ServerUrl, _state.InstallPath);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(address) { UseShellExecute = true });
        }

        ForceClose();
    }

    private WizardStep GetNext(WizardStep current)
    {
        if (current == WizardStep.License && !string.IsNullOrWhiteSpace(_state.InstallErrorMessage))
        {
            return WizardStep.ReadyToInstall;
        }

        var next = NextStep(current);
        while (InstallerDebug.ShouldSkip(next) && next != WizardStep.Finish)
        {
            next = NextStep(next);
        }

        return next;
    }

    private WizardStep GetPrevious(WizardStep current)
    {
        var prev = PreviousStep(current);
        while (InstallerDebug.ShouldSkip(prev) && prev != WizardStep.Welcome)
        {
            prev = PreviousStep(prev);
        }

        return prev;
    }

    private WizardStep NextStep(WizardStep current) => current switch
    {
        WizardStep.Welcome => _state.Repair ? WizardStep.ReadyToInstall : WizardStep.License,
        WizardStep.License => WizardStep.InstallMode,
        WizardStep.InstallMode => WizardStep.InstallLocation,
        WizardStep.InstallLocation => _state.Mode == InstallMode.Standalone
            ? WizardStep.DesktopShortcut
            : WizardStep.SettingsPassword,
        WizardStep.DesktopShortcut => WizardStep.SettingsPassword,
        WizardStep.SettingsPassword => WizardStep.Advanced,
        // Only Current User needs Windows to confirm an account/password — Network Service and
        // Local System need no credential at all, so there's nothing to confirm for them.
        WizardStep.Advanced => NeedsServiceAccountConfirm()
            ? WizardStep.ServiceAccountConfirm
            : WizardStep.ReadyToInstall,
        WizardStep.ServiceAccountConfirm => WizardStep.ReadyToInstall,
        WizardStep.ReadyToInstall => WizardStep.Installing,
        WizardStep.Installing => WizardStep.Finish,
        _ => WizardStep.Finish
    };

    private WizardStep PreviousStep(WizardStep current) => current switch
    {
        WizardStep.License => WizardStep.Welcome,
        WizardStep.InstallMode => WizardStep.License,
        WizardStep.InstallLocation => WizardStep.InstallMode,
        WizardStep.DesktopShortcut => WizardStep.InstallLocation,
        WizardStep.SettingsPassword => _state.Mode == InstallMode.Standalone
            ? WizardStep.DesktopShortcut
            : WizardStep.InstallLocation,
        WizardStep.Advanced => WizardStep.SettingsPassword,
        WizardStep.ServiceAccountConfirm => WizardStep.Advanced,
        WizardStep.ReadyToInstall => _state.Repair
            ? WizardStep.Welcome
            : NeedsServiceAccountConfirm()
                ? WizardStep.ServiceAccountConfirm
                : WizardStep.Advanced,
        _ => WizardStep.Welcome
    };

    private bool NeedsServiceAccountConfirm() =>
        _state.Mode == InstallMode.WindowsService && _state.ServiceAccount == ServiceAccountKind.CurrentUser;

    private void GoTo(WizardStep step)
    {
        object? content;
        try
        {
            content = CreatePage(step);
        }
        catch (Exception ex)
        {
            ReportFatalError(ex, $"opening the {PageName(step)}");
            return;
        }

        _current = step;
        PageHost.Content = content;
        UpdateFooter(step);
        UpdateRail(step);
    }

    private object CreatePage(WizardStep step) => step switch
    {
        WizardStep.Welcome => new WelcomePage(_state, _existingInstall, () => UpdateRail(WizardStep.Welcome)),
        WizardStep.License => new LicenseKeyPage(_state),
        WizardStep.InstallMode => new InstallModePage(_state),
        WizardStep.InstallLocation => new InstallLocationPage(_state),
        WizardStep.DesktopShortcut => new DesktopShortcutPage(_state),
        WizardStep.SettingsPassword => new SettingsPasswordPage(_state),
        WizardStep.Advanced => new AdvancedOptionsPage(_state),
        WizardStep.ServiceAccountConfirm => new ServiceAccountConfirmPage(_state, GoTo),
        WizardStep.ReadyToInstall => _state.Repair ? new ReadyToRepairPage(_state) : new ReadyToInstallPage(_state),
        WizardStep.Installing => new InstallingPage(_state, () => GoTo(WizardStep.Finish), GoTo),
        WizardStep.Finish => new FinishPage(_state),
        WizardStep.Failed => new SetupFailedPage(_state),
        _ => throw new InvalidOperationException($"Unknown wizard step '{step}'.")
    };

    /// <summary>
    /// Logs the exception, replaces the wizard with a failure page, and stops further navigation.
    /// Safe to call from UI-thread exception handlers; ignored if a fatal error was already shown.
    /// </summary>
    public void ReportFatalError(Exception exception, string context)
    {
        if (_fatalReported)
        {
            InstallerLog.Write(context, exception);
            return;
        }

        _fatalReported = true;

        _state.FatalErrorHeading = _current == WizardStep.Installing
            ? _state.Repair ? "Repair failed" : "Installation failed"
            : "Setup couldn't continue";
        _state.FatalErrorContext = context;
        _state.FatalErrorDetail = InstallerLog.FormatUserDetail(exception);
        _state.FatalErrorLogPath = InstallerLog.Write(context, exception);

        try
        {
            _current = WizardStep.Failed;
            PageHost.Content = new SetupFailedPage(_state);
            UpdateFooter(WizardStep.Failed);
        }
        catch (Exception showEx)
        {
            InstallerLog.Write("showing the error page", showEx);
            try
            {
                AppDialog.Inform(
                    this,
                    _state.FatalErrorHeading,
                    $"RFQ Application Setup hit an unexpected error while {context} and had to stop."
                    + $"{Environment.NewLine}{Environment.NewLine}{_state.FatalErrorDetail}"
                    + $"{Environment.NewLine}{Environment.NewLine}A detailed log was saved to:{Environment.NewLine}{_state.FatalErrorLogPath}");
            }
            catch
            {
                // The log is the remaining record.
            }

            ForceClose();
        }
    }

    private static string PageName(WizardStep step) => step switch
    {
        WizardStep.Welcome => "welcome page",
        WizardStep.License => "license key page",
        WizardStep.InstallMode => "setup options page",
        WizardStep.InstallLocation => "install location page",
        WizardStep.DesktopShortcut => "desktop shortcut page",
        WizardStep.SettingsPassword => "Settings password page",
        WizardStep.Advanced => "Advanced options page",
        WizardStep.ServiceAccountConfirm => "Windows account confirmation page",
        WizardStep.ReadyToInstall => "Ready to install page",
        WizardStep.Installing => "installation",
        WizardStep.Finish => "finish page",
        WizardStep.Failed => "error page",
        _ => "setup"
    };

    private void UpdateFooter(WizardStep step)
    {
        switch (step)
        {
            case WizardStep.Welcome:
                BackButton.Visibility = Visibility.Collapsed;
                CancelButton.Visibility = Visibility.Visible;
                NextButton.Visibility = Visibility.Visible;
                NextButton.Content = "Get Started";
                break;
            case WizardStep.ReadyToInstall:
                BackButton.Visibility = Visibility.Visible;
                CancelButton.Visibility = Visibility.Visible;
                NextButton.Visibility = Visibility.Visible;
                NextButton.Content = _state.Repair ? "Repair" : "Install";
                break;
            case WizardStep.Installing:
                BackButton.Visibility = Visibility.Collapsed;
                CancelButton.Visibility = Visibility.Collapsed;
                NextButton.Visibility = Visibility.Collapsed;
                break;
            case WizardStep.Finish:
                BackButton.Visibility = Visibility.Collapsed;
                CancelButton.Visibility = Visibility.Collapsed;
                NextButton.Visibility = Visibility.Visible;
                NextButton.Content = "Finish";
                break;
            case WizardStep.Failed:
                BackButton.Visibility = Visibility.Collapsed;
                CancelButton.Visibility = Visibility.Collapsed;
                NextButton.Visibility = Visibility.Visible;
                NextButton.Content = "Close";
                break;
            default:
                BackButton.Visibility = Visibility.Visible;
                CancelButton.Visibility = Visibility.Visible;
                NextButton.Visibility = Visibility.Visible;
                NextButton.Content = "Next";
                break;
        }

        FooterBar.Visibility = BackButton.Visibility == Visibility.Visible
            || CancelButton.Visibility == Visibility.Visible
            || NextButton.Visibility == Visibility.Visible
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private int RailIndexFor(WizardStep step) => _state.Repair ? RepairRailIndexFor(step) : InstallRailIndexFor(step);

    private static int RepairRailIndexFor(WizardStep step) => step switch
    {
        WizardStep.Welcome => 0,
        WizardStep.ReadyToInstall => 1,
        WizardStep.Installing => 2,
        WizardStep.Failed => 2,
        WizardStep.Finish => 3,
        _ => 0
    };

    private static int InstallRailIndexFor(WizardStep step) => step switch
    {
        WizardStep.Welcome => 0,
        WizardStep.License => 1,
        WizardStep.InstallMode => 2,
        WizardStep.InstallLocation => 2,
        WizardStep.DesktopShortcut => 2,
        WizardStep.SettingsPassword => 3,
        WizardStep.Advanced => 4,
        WizardStep.ServiceAccountConfirm => 5, // conditional step; shares Ready to Install's slot rather than its own label so the rail doesn't visually "skip" a step when it doesn't apply
        WizardStep.ReadyToInstall => 5,
        WizardStep.Installing => 6,
        WizardStep.Finish => 7,
        WizardStep.Failed => 6,
        _ => 0
    };

    private void UpdateRail(WizardStep step)
    {
        var activeIndex = RailIndexFor(step);
        var titles = _state.Repair ? RepairRailTitles : RailTitles;
        var items = new List<RailStep>();

        for (var i = 0; i < titles.Length; i++)
        {
            items.Add(new RailStep
            {
                Title = titles[i],
                Index = i + 1,
                IsActive = i == activeIndex,
                IsCompleted = i < activeIndex
            });
        }

        RailItemsControl.ItemsSource = items;
    }
}
