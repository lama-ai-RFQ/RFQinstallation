using System.Windows;
using System.Windows.Controls;
using RfqInstaller.Core.Config;
using RfqInstaller.Core.Security;
using RfqInstaller.Debug;
using RfqInstaller.Models;

namespace RfqInstaller.Pages;

public partial class ReadyToInstallPage : UserControl, IWizardPage
{
    public ReadyToInstallPage(WizardState state)
    {
        InitializeComponent();

        LicenseKeySummary.Text = InstallerDebug.ShouldSkip(WizardStep.License)
            ? "Skipped (debug)"
            : MaskLicenseKey(state.LicenseKey);
        ModeSummary.Text = state.Mode == InstallMode.WindowsService
            ? "Runs in the background (Windows service)"
            : "Runs only while it is open";
        PathSummary.Text = state.InstallPath;
        NetworkAccessSummary.Text = state.AllowNetworkAccess
            ? "Other computers on the network can connect (Windows Firewall rule for the app's and email sign-in ports)"
            : "This computer only";

        if (state.Mode == InstallMode.Standalone)
        {
            ShortcutRow.Visibility = Visibility.Visible;
            ShortcutSummary.Text = state.CreateDesktopShortcut ? "Yes" : "No";
        }
        else
        {
            ShortcutRow.Visibility = Visibility.Collapsed;
        }

        EncryptionKeySummary.Text = state.AutoGenerateEncryptionKey
            ? EncryptionKeyResolver.ResolveFromInstallPath(state.InstallPath) is not null
                ? "Generate a new key (existing database secrets will be unreadable)"
                : "Generate automatically"
            : "Reuse existing key";

        PostgresPasswordsSummary.Text = state.AutoGeneratePostgresPasswords
            ? "Generate automatically"
            : "Set during setup";

        var credentialManagerWillActuallyWork = state.UseCredentialManager
            && (state.Mode == InstallMode.Standalone
                ? SignedInUser.IsSetupAccount(state.SignedInUserSid)
                : state.ServiceAccount == ServiceAccountKind.CurrentUser &&
                  AccountIdentity.TryResolve(state.ServiceAccountName)?.Equals(AccountIdentity.CurrentSid()) == true);
        PasswordStorageSummary.Text = credentialManagerWillActuallyWork
            ? "Windows Credential Manager"
            : state.UseCredentialManager
                ? ".env file (Credential Manager doesn't work with the chosen service account)"
                : ".env file";

        if (state.Mode == InstallMode.WindowsService)
        {
            ServiceAccountRow.Visibility = Visibility.Visible;
            ServiceAccountSummary.Text = state.ServiceAccount switch
            {
                ServiceAccountKind.CurrentUser => state.ServiceAccountConfirmed
                    ? $"Current User (confirmed: {state.ServiceAccountName})"
                    : "Current User (recommended)",
                ServiceAccountKind.NetworkService => "Network Service",
                _ => "Local System",
            };
        }
        else
        {
            ServiceAccountRow.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>Its last four characters after a few stars: a key is hundreds of characters long, wider than the page.</summary>
    internal static string MaskLicenseKey(string key)
    {
        if (key.Length <= 4)
        {
            return key;
        }

        return new string('*', Math.Min(key.Length - 4, 12)) + key[^4..];
    }

    public bool Validate() => true;
}
