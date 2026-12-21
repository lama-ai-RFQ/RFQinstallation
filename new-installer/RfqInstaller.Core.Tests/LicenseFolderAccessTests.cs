using System.Security.AccessControl;
using System.Security.Principal;
using RfqInstaller.Core.Models;
using RfqInstaller.Core.Orchestration;
using RfqInstaller.Core.Security;
using Xunit;

namespace RfqInstaller.Core.Tests;

/// <summary>
/// An app without administrator rights got "Permission denied" on license-client.dat.lock, so it
/// never reached the license server and found no updates.
/// </summary>
public sealed class LicenseFolderAccessTests : IDisposable
{
    // Local Service stands in for the app's account: no temp folder grants it access.
    private static readonly SecurityIdentifier AppAccount = new(WellKnownSidType.LocalServiceSid, null);
    private readonly string _root = Directory.CreateTempSubdirectory("rfq-license-access-").FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void TheAppsAccountCanWriteTheActivationSetupAlreadySavedAndAnyLaterFile()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "RFQ")).FullName;
        var state = Path.Combine(folder, "license-client.dat");
        File.WriteAllText(state, "state");
        File.WriteAllText(state + ".lock", "\0");
        Assert.False(CanModify(state + ".lock"));

        InstallOrchestrator.GrantLicenseAccess(AppAccount, folder);
        File.WriteAllText(state + ".tmp", "next state");

        Assert.True(CanModify(state));
        Assert.True(CanModify(state + ".lock"));
        Assert.True(CanModify(state + ".tmp"));
    }

    [Fact]
    public void LocalSystemAndAnUnknownAccountChangeNothing()
    {
        var folder = Path.Combine(_root, "RFQ");

        InstallOrchestrator.GrantLicenseAccess(AccountIdentity.LocalSystem, folder);
        InstallOrchestrator.GrantLicenseAccess(null, folder);

        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void RepairingAStandaloneInstallCoversTheSignedInUserNotTheAccountThatApprovedSetup()
    {
        var plan = new RepairPlan
        {
            InstallPath = _root, Mode = InstallMode.Standalone, SignedInUserSid = AppAccount.Value,
        };

        Assert.Equal(new[] { AppAccount }, InstallOrchestrator.RepairedAppAccounts(plan, _ => @"NT AUTHORITY\NetworkService"));
    }

    [Fact]
    public void RepairingAServiceInstallCoversTheServicesAccountsOnce()
    {
        var plan = new RepairPlan { InstallPath = _root, Mode = InstallMode.WindowsService };

        Assert.Equal(
            new[] { AccountIdentity.NetworkService },
            InstallOrchestrator.RepairedAppAccounts(plan, _ => @"NT AUTHORITY\NetworkService"));
        Assert.Empty(InstallOrchestrator.RepairedAppAccounts(plan, _ => null));
    }

    private static bool CanModify(string file) => new FileInfo(file).GetAccessControl()
        .GetAccessRules(true, true, typeof(SecurityIdentifier))
        .Cast<FileSystemAccessRule>()
        .Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                     AppAccount.Equals(rule.IdentityReference) &&
                     rule.FileSystemRights.HasFlag(FileSystemRights.Modify));
}
