using RfqInstaller.Core.Orchestration;
using Xunit;

namespace RfqInstaller.Core.Tests;

public class UninstallLicenseReleaseTests
{
    [Fact]
    public async Task NoAppExecutableMeansTheLicenseWasNotReleased()
    {
        var folder = Directory.CreateTempSubdirectory("rfq-uninstall-license-");
        try
        {
            Assert.False(await UninstallOrchestrator.ReleaseLicenseAsync(folder.FullName, CancellationToken.None));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TheAppsExitCodeSaysWhetherItWasReleased()
    {
        // cmd.exe stands in for the app: with its input closed it exits 0 at once.
        var folder = Directory.CreateTempSubdirectory("rfq-uninstall-license-");
        try
        {
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(folder.FullName, "RFQ_Application.exe"));
            Assert.True(await UninstallOrchestrator.ReleaseLicenseAsync(folder.FullName, CancellationToken.None));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
