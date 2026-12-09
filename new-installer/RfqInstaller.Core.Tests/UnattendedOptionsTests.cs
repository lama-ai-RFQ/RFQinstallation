using RfqInstaller.Core.Models;
using RfqInstaller.Core.Orchestration;
using Xunit;

namespace RfqInstaller.Core.Tests;

public sealed class UnattendedOptionsTests
{
    private static readonly Dictionary<string, string> Files = new()
    {
        [@"C:\keys\license.txt"] = "  LICENSE-KEY\r\n",
        [@"C:\keys\settings.txt"] = "Settings-Password-1\n",
    };

    private static string Read(string path) => Files[path];

    [Fact]
    public void RequestedOnlyWithTheFlag()
    {
        Assert.True(UnattendedOptions.Requested(new[] { "--UNATTENDED" }));
        Assert.False(UnattendedOptions.Requested(new[] { "--elevate-resume", "handoff.json" }));
    }

    [Fact]
    public void DefaultsMatchTheWizardForAServiceInstall()
    {
        var (options, error) = UnattendedOptions.Parse(new[]
        {
            "--unattended", "--license-key-file", @"C:\keys\license.txt",
            "--settings-password-file", @"C:\keys\settings.txt",
        });

        Assert.Null(error);
        var plan = options!.ToPlan(Read);
        Assert.Equal("LICENSE-KEY", plan.LicenseKey);
        Assert.Equal("Settings-Password-1", plan.SettingsPassword);
        Assert.Equal(InstallMode.WindowsService, plan.Mode);
        Assert.Equal(UnattendedOptions.DefaultInstallPath, plan.InstallPath);
        Assert.Equal("customer", plan.UpdateChannel);
        Assert.Equal("https://localhost", plan.ServerUrl);
        Assert.True(plan.CreateDesktopShortcut);
        Assert.True(plan.AllowNetworkAccess);
        // No one is at the screen: no browser, and the one service account that needs no typed password.
        Assert.False(plan.LaunchAfterFinish);
        Assert.Equal(ServiceAccountKind.LocalSystem, plan.ServiceAccount);
        Assert.False(plan.UseCredentialManager);
        Assert.False(options.StopRunningProcesses);
    }

    [Fact]
    public void EveryOptionReachesThePlan()
    {
        var (options, error) = UnattendedOptions.Parse(new[]
        {
            "--unattended", "--license-key-file", @"C:\keys\license.txt",
            "--settings-password-file", @"C:\keys\settings.txt", "--install-path", @"D:\RFQ",
            "--mode", "standalone", "--update-channel", "Internal", "--server-url", "https://canary",
            "--no-desktop-shortcut", "--no-network-access", "--stop-running-processes",
        });

        Assert.Null(error);
        var plan = options!.ToPlan(Read, signedInUserSid: "S-1-5-21-1", signedInUserDesktop: @"C:\Users\a\Desktop");
        Assert.Equal(@"D:\RFQ", plan.InstallPath);
        Assert.Equal(InstallMode.Standalone, plan.Mode);
        Assert.Equal("internal", plan.UpdateChannel);
        Assert.Equal("https://canary", plan.ServerUrl);
        Assert.False(plan.CreateDesktopShortcut);
        Assert.False(plan.AllowNetworkAccess);
        Assert.Equal("S-1-5-21-1", plan.SignedInUserSid);
        Assert.Equal(@"C:\Users\a\Desktop", plan.SignedInUserDesktop);
        Assert.True(options.StopRunningProcesses);
    }

    [Theory]
    [InlineData("--settings-password-file", @"C:\keys\settings.txt", "--license-key-file is required.")]
    [InlineData("--license-key-file", @"C:\keys\license.txt", "--settings-password-file is required.")]
    public void BothSecretFilesAreRequired(string option, string value, string expected)
    {
        var (options, error) = UnattendedOptions.Parse(new[] { "--unattended", option, value });

        Assert.Null(options);
        Assert.Equal(expected, error);
    }

    [Theory]
    [InlineData(new[] { "--unattended", "--license-key-file" }, "--license-key-file needs a value.")]
    [InlineData(new[] { "--unattended", "--license-key-file", "--no-network-access" }, "--license-key-file needs a value.")]
    [InlineData(new[] { "--unattended", "--mode", "desktop" }, "--mode must be service or standalone, not desktop.")]
    [InlineData(new[] { "--unattended", "--update-channel", "beta" }, "--update-channel must be customer, internal or e2e, not beta.")]
    [InlineData(new[] { "--unattended", "--license-key", "abc" }, "Unknown option --license-key.")]
    public void ABadArgumentIsReportedNotThrown(string[] args, string expected)
    {
        var (options, error) = UnattendedOptions.Parse(args);

        Assert.Null(options);
        Assert.Equal(expected, error);
    }

    [Theory]
    [InlineData("Customer ID: acme\nExpiration Date: 2028-12-08\nLicense Key:\nRFQ.abc.def\n")]
    [InlineData("  RFQ.abc.def\r\n")]
    public void TheKeyIsReadFromTheLicenseFileAsIssued(string content)
    {
        Assert.Equal("RFQ.abc.def", UnattendedOptions.LicenseKeyIn(content));
    }

    [Fact]
    public void AnEmptySecretFileStopsBeforeInstalling()
    {
        var (options, _) = UnattendedOptions.Parse(new[]
        {
            "--unattended", "--license-key-file", "empty", "--settings-password-file", @"C:\keys\settings.txt",
        });

        var error = Assert.Throws<InvalidOperationException>(
            () => options!.ToPlan(path => path == "empty" ? " \n" : Read(path)));
        Assert.Contains("license key file empty is empty", error.Message);
    }
}
