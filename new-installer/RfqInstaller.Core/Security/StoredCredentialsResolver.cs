using RfqInstaller.Core.Config;

namespace RfqInstaller.Core.Security;

public record StoredCredential(string DisplayName, string EnvKey, string? Value, string Source);

/// <summary>
/// Resolves the current value of each installer-managed secret regardless of which store actually
/// holds it, for a single "view stored credentials" experience: Credential Manager if that's what
/// was chosen (and the service account can actually use it), or the plaintext value already sitting
/// in `.env` otherwise (the customer's explicit, accepted alternative). Resolving is read-only.
/// </summary>
public static class StoredCredentialsResolver
{
    private static readonly (string DisplayName, string EnvKey, string CredentialManagerTarget)[] Entries =
    {
        ("PostgreSQL superuser (postgres)", "SQL_SUPER_USER", "RFQApplication_SQL_SUPER_USER"),
        ("RFQ database user (rfq_user)", "RFQ_USER_PASSWORD", "RFQApplication_RFQ_USER_PASSWORD"),
        ("Settings page password", "SETTINGS_PASSWORD", "RFQApplication_SETTINGS_PASSWORD"),
    };

    /// <summary>
    /// Uninstall with its data: removes the passwords from Windows Credential Manager. They are private to
    /// the account that installed, so another account's uninstall finds none to remove.
    /// </summary>
    public static void DeleteStored()
    {
        foreach (var (_, _, credentialManagerTarget) in Entries)
            CredentialManagerWriter.TryDelete(credentialManagerTarget);
    }

    public static List<StoredCredential> ResolveAll(string installPath)
    {
        var envValues = EnvFileReader.Read(installPath);

        var results = new List<StoredCredential>();
        foreach (var (displayName, envKey, credentialManagerTarget) in Entries)
        {
            envValues.TryGetValue(envKey, out var rawValue);

            if (rawValue != CredentialManagerWriter.Sentinel)
            {
                // Bundled templates contain human-readable your_* placeholders. They are not
                // recoverable credentials and must never be attempted against an existing cluster.
                results.Add(string.IsNullOrEmpty(rawValue) ||
                            rawValue.StartsWith("your_", StringComparison.OrdinalIgnoreCase)
                    ? new StoredCredential(displayName, envKey, null, "not set")
                    : new StoredCredential(displayName, envKey, rawValue, ".env file"));
                continue;
            }

            var fromCredentialManager = CredentialManagerReader.TryRead(credentialManagerTarget);
            results.Add(fromCredentialManager is not null
                ? new StoredCredential(displayName, envKey, fromCredentialManager, "Windows Credential Manager")
                : new StoredCredential(displayName, envKey, null, "could not be resolved"));
        }

        return results;
    }
}
