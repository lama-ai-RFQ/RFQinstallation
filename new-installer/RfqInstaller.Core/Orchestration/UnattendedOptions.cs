using RfqInstaller.Core.Models;

namespace RfqInstaller.Core.Orchestration;

/// <summary>
/// Setup run from the command line (<c>ScintSetup.exe --unattended ...</c>), for an install with no one at the
/// screen: what the wizard's pages collect, given as options, turned into the same <see cref="InstallPlan"/> the
/// wizard hands the orchestrator. The license key (the license file as issued) and the Settings password are
/// read from files, so neither appears in the process list.
/// </summary>
public sealed record UnattendedOptions
{
    public const string Flag = "--unattended";
    public const string DefaultInstallPath = @"C:\Program Files\RFQ Application";

    public required string LicenseKeyFile { get; init; }
    public required string SettingsPasswordFile { get; init; }
    public string InstallPath { get; init; } = DefaultInstallPath;
    public InstallMode Mode { get; init; } = InstallMode.WindowsService;
    public string UpdateChannel { get; init; } = "customer";
    public string ServerUrl { get; init; } = "https://localhost";
    public bool CreateDesktopShortcut { get; init; } = true;
    public bool AllowNetworkAccess { get; init; } = true;
    /// <summary>Stop programs that hold files in the install folder, which the wizard asks about.</summary>
    public bool StopRunningProcesses { get; init; }

    public const string Usage =
        "ScintSetup.exe --unattended --license-key-file <path> --settings-password-file <path> [options]\n" +
        "  --install-path <folder>        default C:\\Program Files\\RFQ Application\n" +
        "  --mode service|standalone      default service (a Windows service running as Local System)\n" +
        "  --update-channel <channel>     customer (default), internal or e2e, as the license allows\n" +
        "  --server-url <url>             default https://localhost\n" +
        "  --no-desktop-shortcut\n" +
        "  --no-network-access            do not open the app's ports in Windows Firewall\n" +
        "  --stop-running-processes       stop programs that hold files in the install folder\n" +
        "Run it from an administrator prompt. It exits 0 when the install succeeded.";

    public static bool Requested(IEnumerable<string> args) =>
        args.Any(arg => string.Equals(arg, Flag, StringComparison.OrdinalIgnoreCase));

    /// <summary>The options the arguments give, or why they cannot be used.</summary>
    public static (UnattendedOptions? Options, string? Error) Parse(IReadOnlyList<string> args)
    {
        try
        {
            return ParseOrThrow(args);
        }
        catch (ArgumentException missing)
        {
            return (null, missing.Message);
        }
    }

    private static (UnattendedOptions? Options, string? Error) ParseOrThrow(IReadOnlyList<string> args)
    {
        string? licenseFile = null, passwordFile = null, installPath = null, channel = null, serverUrl = null;
        var mode = InstallMode.WindowsService;
        bool shortcut = true, network = true, stop = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            string? Value()
            {
                if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    return null;
                return args[++i];
            }

            switch (arg.ToLowerInvariant())
            {
                case Flag:
                    break;
                case "--license-key-file":
                    licenseFile = Value() ?? throw Missing(arg);
                    break;
                case "--settings-password-file":
                    passwordFile = Value() ?? throw Missing(arg);
                    break;
                case "--install-path":
                    installPath = Value() ?? throw Missing(arg);
                    break;
                case "--update-channel":
                    channel = (Value() ?? throw Missing(arg)).Trim().ToLowerInvariant();
                    if (channel is not ("customer" or "internal" or "e2e"))
                        return (null, $"--update-channel must be customer, internal or e2e, not {channel}.");
                    break;
                case "--server-url":
                    serverUrl = Value() ?? throw Missing(arg);
                    break;
                case "--mode":
                    var value = (Value() ?? throw Missing(arg)).Trim().ToLowerInvariant();
                    if (value is not ("service" or "standalone"))
                        return (null, $"--mode must be service or standalone, not {value}.");
                    mode = value == "service" ? InstallMode.WindowsService : InstallMode.Standalone;
                    break;
                case "--no-desktop-shortcut":
                    shortcut = false;
                    break;
                case "--no-network-access":
                    network = false;
                    break;
                case "--stop-running-processes":
                    stop = true;
                    break;
                default:
                    return (null, $"Unknown option {arg}.");
            }
        }

        if (licenseFile is null)
            return (null, "--license-key-file is required.");
        if (passwordFile is null)
            return (null, "--settings-password-file is required.");
        return (new UnattendedOptions
        {
            LicenseKeyFile = licenseFile,
            SettingsPasswordFile = passwordFile,
            InstallPath = installPath ?? DefaultInstallPath,
            Mode = mode,
            UpdateChannel = channel ?? "customer",
            ServerUrl = serverUrl ?? "https://localhost",
            CreateDesktopShortcut = shortcut,
            AllowNetworkAccess = network,
            StopRunningProcesses = stop,
        }, null);
    }

    /// <summary>
    /// The plan the wizard would build from the same answers. A service runs as Local System: the other accounts
    /// need a Windows password typed at the screen. With Local System the passwords are kept in .env, as the
    /// wizard does for that account (Credential Manager cannot be read by it).
    /// </summary>
    public InstallPlan ToPlan(Func<string, string> readFile, string? signedInUserSid = null,
                              string? signedInUserDesktop = null) => new()
    {
        LicenseKey = LicenseKeyIn(Secret(readFile, LicenseKeyFile, "license key")),
        SettingsPassword = Secret(readFile, SettingsPasswordFile, "Settings password"),
        Mode = Mode,
        InstallPath = InstallPath,
        CreateDesktopShortcut = CreateDesktopShortcut,
        LaunchAfterFinish = false,
        ServerUrl = ServerUrl,
        AllowNetworkAccess = AllowNetworkAccess,
        UseCredentialManager = false,
        ServiceAccount = ServiceAccountKind.LocalSystem,
        UpdateChannel = UpdateChannel,
        SignedInUserSid = signedInUserSid,
        SignedInUserDesktop = signedInUserDesktop,
    };

    /// <summary>
    /// The key in a license file as we issue it (a header, then the key on its own line), or the file's text when
    /// it holds only the key.
    /// </summary>
    public static string LicenseKeyIn(string content) =>
        content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(word => word.StartsWith("RFQ.", StringComparison.Ordinal)) ?? content.Trim();

    private static string Secret(Func<string, string> readFile, string path, string what)
    {
        var value = readFile(path).Trim();
        if (value.Length == 0)
            throw new InvalidOperationException($"The {what} file {path} is empty.");
        return value;
    }

    private static ArgumentException Missing(string option) => new($"{option} needs a value.");
}
