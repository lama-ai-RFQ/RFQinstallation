namespace RfqInstaller.Core.Security;

/// <summary>
/// Which sign-ins are tried to check one typed Windows password, and what is said when it is refused.
/// Windows counts every refused password and locks the account after a few (10 by default), so a
/// password it refuses is tried once per account, never once per way of signing in.
/// </summary>
public static class WindowsLogonCheck
{
    internal const int Accepted = 0;
    internal const int LogonFailure = 1326;
    internal const int AccountRestriction = 1327;
    internal const int PasswordExpired = 1330;
    internal const int AccountDisabled = 1331;
    internal const int NoSuchAccount = 1332;
    internal const int LogonTypeNotGranted = 1385;
    internal const int PasswordMustChange = 1907;
    internal const int AccountLockedOut = 1909;

    /// <summary>Signs in once with the typed password. Returns the Windows error, or 0 when it was accepted.</summary>
    internal delegate int Attempt(string? domain, string user, int logonType);

    /// <summary>
    /// The names Windows may know this one account by. A local user linked to a Microsoft account can
    /// refuse the right password under its local name, so its Microsoft name is tried as well.
    /// </summary>
    internal static IReadOnlyList<(string? Domain, string User)> Identities(
        string domain, string user, IEnumerable<string> microsoftEmails)
    {
        var identities = new List<(string? Domain, string User)> { (domain, user) };
        foreach (var email in microsoftEmails.Distinct(StringComparer.OrdinalIgnoreCase))
            identities.Add(("MicrosoftAccount", email));
        return identities;
    }

    /// <summary>
    /// 0 when a sign-in was accepted, otherwise the error to explain. Another logon type is tried only
    /// where Windows does not let the account use this one, which says nothing about the password.
    /// </summary>
    internal static int Run(
        IEnumerable<(string? Domain, string User)> identities, IReadOnlyList<int> logonTypes, Attempt attempt)
    {
        var result = LogonFailure;
        foreach (var (domain, user) in identities)
        {
            foreach (var logonType in logonTypes)
            {
                var error = attempt(domain, user, logonType);
                if (error == Accepted)
                    return Accepted;
                // The password is right, or not looked at: another name for the account changes nothing.
                if (error is AccountLockedOut or PasswordExpired or PasswordMustChange or AccountDisabled or AccountRestriction)
                    return error;
                result = error;
                if (error != LogonTypeNotGranted)
                    break;
            }
        }

        return result;
    }

    /// <summary>What the Windows Security dialog says; <paramref name="previousError"/> is 0 the first time.</summary>
    internal static string PromptMessage(string account, int previousError) => previousError switch
    {
        Accepted => $"Enter the Windows password for {account} (not a PIN).",
        AccountLockedOut =>
            $"Windows has locked {account} for now after too many wrong passwords. Even the right password is refused " +
            "until the lock ends, usually after 10 minutes. Wait, then enter the Windows password (not a PIN).",
        PasswordExpired or PasswordMustChange =>
            $"The Windows password for {account} has expired. Press Ctrl+Alt+Delete, choose Change a password, " +
            "then enter the new password here.",
        AccountDisabled => $"{account} is turned off in Windows. Enter an administrator account that is in use.",
        AccountRestriction =>
            $"Windows does not let {account} sign in this way. The account needs a password and must be allowed to sign in now.",
        NoSuchAccount => $"Windows does not know the account {account}. Enter an administrator account of this computer.",
        _ => $"The password was not accepted. Enter the Windows password for {account} (not a PIN).",
    };
}
