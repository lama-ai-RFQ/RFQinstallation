using System.IO;
using System.Runtime.InteropServices;
using RfqInstaller.Core.Orchestration;
using RfqInstaller.Core.Processes;
using RfqInstaller.Core.Security;
using RfqInstaller.Logging;

namespace RfqInstaller;

/// <summary>
/// <c>ScintSetup.exe --unattended ...</c>: the install the wizard runs, with its answers given as options
/// (<see cref="UnattendedOptions"/>) and no window. Progress goes to the console it was started from and to the
/// installer log; the exit code is 0 when the install succeeded, 1 when it failed and 2 when the options are wrong.
/// </summary>
internal static class UnattendedInstall
{
    public static async Task<int> RunAsync(string[] args)
    {
        AttachConsole(AttachParentProcess);
        var (options, error) = UnattendedOptions.Parse(args);
        if (options is null)
        {
            Say(error!);
            Say(UnattendedOptions.Usage);
            return 2;
        }

        InstallerLog.Write("unattended install started", extra:
            $"install path {options.InstallPath}, mode {options.Mode}, channel {options.UpdateChannel}");
        try
        {
            string? sid = null, desktop = null;
            try
            {
                var account = SignedInUser.Detect();
                (sid, desktop) = (account.Sid, account.DesktopDirectory);
            }
            catch (Exception ex)
            {
                // No one signed in (a remote shell): the shortcut goes to this account's desktop.
                InstallerLog.Write("detecting the signed-in Windows account", ex);
            }

            var plan = options.ToPlan(File.ReadAllText, sid, desktop);
            using var tools = new BundledTools();
            tools.Extract();
            var orchestrator = new InstallOrchestrator(tools.NssmPath, tools.UninstallerPath,
                interaction: new Interaction(options.StopRunningProcesses));
            var progress = new ConsoleProgress();
            var result = await orchestrator.RunAsync(plan, progress, CancellationToken.None);
            if (result.Success)
            {
                if (result.Warning is { } warning)
                    Say($"Warning: {warning}");
                Say($"Installed. Open {InstallOrchestrator.BrowserAddress(options.ServerUrl, options.InstallPath)}");
                InstallerLog.Write("unattended install finished", extra:
                    $"installed version {ExistingInstallDetector.ReadInstalledVersion(options.InstallPath) ?? "unknown"}" +
                    (result.Warning is { } logged ? $"{Environment.NewLine}Warning: {logged}" : ""));
                return 0;
            }

            InstallerLog.Write("unattended install failed", result.Cause, extra: result.ErrorMessage);
            Say($"Install failed: {result.ErrorMessage}");
        }
        catch (Exception ex)
        {
            InstallerLog.Write("unattended install failed", ex);
            Say($"Install failed: {InstallerLog.FormatUserDetail(ex)}");
        }

        Say($"Details: {InstallerLog.LogPath}");
        return 1;
    }

    private static void Say(string line)
    {
        try
        {
            Console.Out.WriteLine(line);
            Console.Out.Flush();
        }
        catch
        {
            // No console to write to: the installer log has it.
        }
    }

    /// <summary>Each new step as it is reported, in order (Progress&lt;T&gt; would post it to the dispatcher later).</summary>
    private sealed class ConsoleProgress : IProgress<InstallStepProgress>
    {
        private readonly object _gate = new();
        private string? _lastStep;

        public void Report(InstallStepProgress step)
        {
            lock (_gate)
            {
                if (step.StepName == _lastStep)
                    return;
                _lastStep = step.StepName;
                Say($"[{step.FractionComplete * 100,3:0}%] {step.StepName}");
            }
        }
    }

    /// <summary>Programs holding install files are stopped only when the options say so.</summary>
    private sealed class Interaction(bool stop) : IInstallInteraction
    {
        public Task<bool> ConfirmStopRunningProcessesAsync(
            IReadOnlyList<RunningProcessInfo> processes, CancellationToken cancellationToken) =>
            Task.FromResult(stop);
    }

    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);
}
