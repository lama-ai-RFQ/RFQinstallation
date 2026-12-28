using System.IO;
using System.Windows;
using RfqInstaller.Core.Orchestration;

namespace RfqInstaller.Uninstall;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => Close();

    private void ViewPasswordsButton_Click(object sender, RoutedEventArgs e)
    {
        var installPath = AppContext.BaseDirectory.TrimEnd('\\');
        new CredentialsViewerWindow(installPath) { Owner = this }.ShowDialog();
    }

    private async void UninstallButton_Click(object sender, RoutedEventArgs e)
    {
        var installPath = AppContext.BaseDirectory.TrimEnd('\\');
        var deleteDatabase = DeleteDatabaseCheck.IsChecked == true;
        if (deleteDatabase && !ConfirmDeletingData(installPath))
            return;

        OptionsPanel.IsEnabled = false;
        UninstallButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        StatusText.Visibility = Visibility.Visible;
        ProgressBar.Visibility = Visibility.Visible;

        var progress = new Progress<string>(msg => StatusText.Text = msg);
        var orchestrator = new UninstallOrchestrator();

        try
        {
            // Closing programs and deleting files wait on the disk; keep the window responsive.
            await Task.Run(() => orchestrator.RunAsync(installPath, deleteDatabase, progress, CancellationToken.None));
            if (orchestrator.LicenseReleased == false)
            {
                MessageBox.Show(
                    this,
                    "RFQ Application was removed, but the license server could not be told, so this computer still "
                    + "counts against your license. Ask Scint support to free this device before installing on another computer.",
                    "License Not Released",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            StatusText.Text = "Uninstall complete. Finishing up...";
            using var cleanup = UninstallOrchestrator.ScheduleUninstallerDeletion(installPath, Environment.ProcessId);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Uninstall finished with an error: {ex.Message}";
            UninstallButton.Content = "Close";
            UninstallButton.IsEnabled = true;
            UninstallButton.Click -= UninstallButton_Click;
            UninstallButton.Click += (_, _) => Close();
            CancelButton.Visibility = Visibility.Collapsed;
            ProgressBar.Visibility = Visibility.Collapsed;
            return;
        }

        Application.Current.Shutdown();
    }

    private bool ConfirmDeletingData(string installPath)
    {
        var message = $"Permanently delete the database, documents, settings, license key and stored passwords in {installPath}?";
        if (UninstallOrchestrator.KeptBackups(installPath) is { } backups)
            message += Environment.NewLine + Environment.NewLine + $"The database backups in {backups} are kept.";
        return MessageBox.Show(this, message, "Delete All Data?", MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No) == MessageBoxResult.Yes;
    }
}
