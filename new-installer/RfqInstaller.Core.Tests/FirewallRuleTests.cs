using RfqInstaller.Core.Networking;
using RfqInstaller.Core.Orchestration;
using RfqInstaller.Core.Processes;
using Xunit;

namespace RfqInstaller.Core.Tests;

public class FirewallRuleTests
{
    [Fact]
    public void AddRuleOpensOnlyTheGivenPortsOnDomainAndPrivateNetworks()
    {
        var args = FirewallRule.AddArguments(FirewallRule.AppRuleName, new[] { 8000, 8502, 8503 });

        Assert.Equal(new[] { "advfirewall", "firewall", "add", "rule" }, args.Take(4));
        Assert.Contains("name=RFQ-Application-HTTPS", args);
        Assert.Contains("dir=in", args);
        Assert.Contains("action=allow", args);
        Assert.Contains("protocol=TCP", args);
        Assert.Contains("localport=8000,8502,8503", args);
        Assert.Contains("profile=domain,private", args);
        Assert.DoesNotContain(args, a => a.Contains("public", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void NoArgumentContainsSpacesOrQuotes()
    {
        // netsh re-parses its command line; values with spaces would be split.
        var all = FirewallRule.AddArguments(FirewallRule.AppRuleName, new[] { 443, 8502 })
            .Concat(FirewallRule.DeleteArguments(FirewallRule.AppRuleName))
            .Concat(FirewallRule.ShowArguments(FirewallRule.AppRuleName));
        Assert.All(all, a => Assert.False(a.Any(c => char.IsWhiteSpace(c) || c == '"'), a));
    }

    [Fact]
    public void TheAppsOwnProgramsLetInThisComputerOnly()
    {
        var programs = FirewallRule.Programs(@"C:\Program Files\RFQ Application");
        Assert.Equal(new[] { "RFQ_Application.exe", "caddy.exe" }, programs.Select(Path.GetFileName));

        var args = FirewallRule.AddThisComputerArguments(programs[1]);
        Assert.Contains(@"program=C:\Program Files\RFQ Application\_internal\caddy\caddy.exe", args);
        Assert.Contains("remoteip=127.0.0.1", args);
        // A blocking rule would win over the rule that opens the port to other computers.
        Assert.Contains("action=allow", args);
        Assert.Contains("profile=any", args);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    [InlineData(-1)]
    public void RejectsInvalidPorts(int port)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FirewallRule.AddArguments(FirewallRule.AppRuleName, new[] { 8000, port }));
    }

    [Theory]
    [InlineData("")]
    [InlineData("ORYX Inspect")]
    [InlineData("bad\"name")]
    public void RejectsNamesNetshWouldSplit(string name)
    {
        Assert.Throws<ArgumentException>(() => FirewallRule.DeleteArguments(name));
    }

    [Fact]
    public void ExistenceComesFromTheExitCodeNotTheTranslatedText()
    {
        Assert.True(FirewallRule.ShowOutputMeansExists(new ProcessResult(0, "Regelname: RFQ-Application-HTTPS", "")));
        Assert.False(FirewallRule.ShowOutputMeansExists(new ProcessResult(1, "No rules match the specified criteria.", "")));
    }

    [Fact]
    public void WarningTellsTheUserWhatToOpen()
    {
        var warning = InstallOrchestrator.FirewallWarning(new[] { 8443, 8502, 8503 }, "access denied");
        Assert.Contains("ports 8443, 8502, 8503", warning);
        Assert.Contains("access denied", warning);
    }

    [Fact]
    public void AppPortComesFromTheInstallsEnvFile()
    {
        var dir = Directory.CreateTempSubdirectory("rfq-port-").FullName;
        try
        {
            Assert.Equal(InstallOrchestrator.DefaultAppPort, InstallOrchestrator.AppPort(dir));
            File.WriteAllText(Path.Combine(dir, ".env"), "SERVER_URL=https://localhost\nPORT=8443\n");
            Assert.Equal(8443, InstallOrchestrator.AppPort(dir));
            File.WriteAllText(Path.Combine(dir, ".env"), "PORT=not-a-port\n");
            Assert.Equal(InstallOrchestrator.DefaultAppPort, InstallOrchestrator.AppPort(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OtherComputersGetTheAppAndBothEmailSignInPorts()
    {
        var dir = Directory.CreateTempSubdirectory("rfq-ports-").FullName;
        try
        {
            Assert.Equal(new[] { 8000, 8502, 8503 }, InstallOrchestrator.NetworkPorts(dir));
            File.WriteAllText(Path.Combine(dir, ".env"), "PORT=8443\nOAUTH_PORT_LOGIN=9502\nOAUTH_PORT_SEND_RECEIVE=not-a-port\n");
            Assert.Equal(new[] { 8443, 9502, 8503 }, InstallOrchestrator.NetworkPorts(dir));
            File.WriteAllText(Path.Combine(dir, ".env"), "OAUTH_PORT_LOGIN=8000\n");
            Assert.Equal(new[] { 8000, 8503 }, InstallOrchestrator.NetworkPorts(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void BrowserAddressIncludesTheAppPort()
    {
        var dir = Directory.CreateTempSubdirectory("rfq-address-").FullName;
        try
        {
            Assert.Equal("https://office-pc:8000", InstallOrchestrator.BrowserAddress("https://office-pc", dir));
            File.WriteAllText(Path.Combine(dir, ".env"), "PORT=8443\n");
            Assert.Equal("https://office-pc:8443", InstallOrchestrator.BrowserAddress("https://office-pc/", dir));
            // A SERVER_URL that names its own port wins.
            Assert.Equal("https://rfq.example.com:9000", InstallOrchestrator.BrowserAddress("https://rfq.example.com:9000", dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
