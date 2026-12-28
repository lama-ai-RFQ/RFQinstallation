using RfqInstaller.Core.Processes;

namespace RfqInstaller.Core.Networking;

/// <summary>
/// The inbound Windows Firewall rules, found by name; uninstall removes them.
///
/// <see cref="AppRuleName"/> lets other computers on the network open the app and finish an email
/// sign-in (the browser returns to the sign-in ports). Install creates it when the user allows network
/// access, repair moves it to the current ports. It applies to the domain and private profiles only, so
/// a laptop on public Wi-Fi stays closed.
///
/// <see cref="ThisComputerRuleName"/> keeps Windows from asking about the app. Windows asks when a
/// program on the user's desktop listens on the network and has no rule of its own, so an install that
/// runs only while it is open got one question for the app and one for Caddy. These rules let in this
/// computer only. A blocking rule would stop the questions too, but it would win over any rule that
/// opens the port, the one above included.
///
/// Uses netsh (always present, no PowerShell module needed). Except for the programs' paths, the rule
/// names and values contain no spaces, so netsh's own argument parsing can't split them.
/// </summary>
public static class FirewallRule
{
    /// <summary>The rule's name in Windows Defender Firewall (no spaces; see the class remarks).</summary>
    public const string AppRuleName = "RFQ-Application-HTTPS";

    /// <summary>The name of the rules for the app's own programs, one for each.</summary>
    public const string ThisComputerRuleName = "RFQ-Application-This-Computer";

    public const string Profiles = "domain,private";

    /// <summary>The programs that listen on the network: the app (its sign-in ports) and Caddy (the app's port; windows/https_front.py).</summary>
    public static IReadOnlyList<string> Programs(string installPath) =>
    [
        Path.Combine(installPath, "RFQ_Application.exe"),
        Path.Combine(installPath, "_internal", "caddy", "caddy.exe"),
    ];

    public static IReadOnlyList<string> AddThisComputerArguments(string program) =>
    [
        "advfirewall", "firewall", "add", "rule",
        $"name={ThisComputerRuleName}", "dir=in", "action=allow", $"program={program}",
        "remoteip=127.0.0.1", "profile=any", "enable=yes",
    ];

    public static IReadOnlyList<string> AddArguments(string name, IReadOnlyList<int> ports)
    {
        if (ports.Count == 0)
            throw new ArgumentException("At least one port is required.", nameof(ports));
        foreach (var port in ports)
            ValidatePort(port);
        ValidateName(name);
        var localPorts = string.Join(",", ports.Distinct().Select(p => p.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return new[]
        {
            "advfirewall", "firewall", "add", "rule",
            $"name={name}", "dir=in", "action=allow", "protocol=TCP",
            $"localport={localPorts}", $"profile={Profiles}", "enable=yes",
        };
    }

    public static IReadOnlyList<string> DeleteArguments(string name)
    {
        ValidateName(name);
        return new[] { "advfirewall", "firewall", "delete", "rule", $"name={name}" };
    }

    public static IReadOnlyList<string> ShowArguments(string name)
    {
        ValidateName(name);
        return new[] { "advfirewall", "firewall", "show", "rule", $"name={name}" };
    }

    /// <summary>
    /// netsh exits 0 when the rule exists and 1 ("No rules match...") when it doesn't. Only the exit
    /// code is used: the text is translated on non-English Windows.
    /// </summary>
    public static bool ShowOutputMeansExists(ProcessResult result) => result.ExitCode == 0;

    public static async Task<bool> ExistsAsync(string name, CancellationToken cancellationToken)
    {
        var result = await HiddenProcessRunner.RunAsync("netsh.exe", ShowArguments(name), cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return ShowOutputMeansExists(result);
    }

    /// <summary>Replace any rule with this name by one for <paramref name="ports"/>. Throws when netsh fails.</summary>
    public static async Task EnsureAsync(string name, IReadOnlyList<int> ports, CancellationToken cancellationToken)
    {
        await RemoveAsync(name, cancellationToken).ConfigureAwait(false);
        await AddAsync(AddArguments(name, ports), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Replace the rules for the app's own programs. Throws when netsh fails.</summary>
    public static async Task EnsureThisComputerAsync(string installPath, CancellationToken cancellationToken)
    {
        await RemoveAsync(ThisComputerRuleName, cancellationToken).ConfigureAwait(false);
        foreach (var program in Programs(installPath))
            await AddAsync(AddThisComputerArguments(program), cancellationToken).ConfigureAwait(false);
    }

    private static async Task AddAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var result = await HiddenProcessRunner.RunAsync("netsh.exe", arguments, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            var output = (result.StdOut + " " + result.StdErr).Trim();
            throw new InvalidOperationException($"netsh could not add the firewall rule (exit {result.ExitCode}): {output}");
        }
    }

    /// <summary>Remove the rule if present. Never throws for a missing rule.</summary>
    public static async Task RemoveAsync(string name, CancellationToken cancellationToken)
    {
        // Exit code 1 means "no rule matched", which is fine.
        await HiddenProcessRunner.RunAsync("netsh.exe", DeleteArguments(name), cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    private static void ValidatePort(int port)
    {
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "Port must be between 1 and 65535.");
        }
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Any(c => char.IsWhiteSpace(c) || c == '"'))
        {
            throw new ArgumentException("The rule name must not contain spaces or quotes.", nameof(name));
        }
    }
}
