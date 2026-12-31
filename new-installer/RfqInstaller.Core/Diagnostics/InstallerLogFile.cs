using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using RfqInstaller.Core.Security;

namespace RfqInstaller.Core.Diagnostics;

/// <summary>Where Setup's log is: one file for installs, repairs and everything they ask Windows for.</summary>
[SupportedOSPlatform("windows")]
public static class InstallerLogFile
{
    private const string FolderName = "RFQ Application Setup";
    private const string FileName = "installer.log";

    /// <summary>
    /// C:\ProgramData\RFQ Application Setup, the same for every account. Setup's first window runs
    /// as the signed-in user and its elevated one possibly as another account (whoever approved the
    /// administrator prompt), so a per-user folder splits one run's log across two profiles. Falls
    /// back to the per-user folder if the shared one can't be written.
    /// </summary>
    public static string Folder { get; } = PickFolder(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    public static string FilePath { get; } = Path.Combine(Folder, FileName);

    internal static string PickFolder(string sharedRoot, string userRoot)
    {
        var shared = Path.Combine(sharedRoot, FolderName);
        try
        {
            var created = !Directory.Exists(shared);
            Directory.CreateDirectory(shared);
            if (created)
            {
                // Whoever creates it first, the other window's account must be able to append.
                TryOpenToAllUsers(shared);
            }

            File.AppendAllText(Path.Combine(shared, FileName), string.Empty);
            return shared;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Path.Combine(userRoot, FolderName);
        }
    }

    private static void TryOpenToAllUsers(string directory)
    {
        try
        {
            FolderAccess.Grant(directory, FileSystemRights.Modify, new[] { AccountIdentity.AuthenticatedUsers });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or IdentityNotMappedException)
        {
            // The log still works for this account; the other one falls back to its own folder.
        }
    }
}
