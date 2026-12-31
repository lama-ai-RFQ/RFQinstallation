namespace RfqInstaller.Core.Orchestration;

/// <summary>
/// What an install folder holds, by name, for the uninstaller. The folder was chosen by the user and can
/// hold files that aren't ours, so nothing is removed that isn't named here.
/// </summary>
internal static class InstalledFiles
{
    // Removed last, so an uninstall that stops halfway can be run again: the app releases its own license.
    private static readonly string[] ProgramFiles =
    [
        "RFQ_Application.exe", Desktop.DesktopAppSetup.ExecutableName, Releases.ReleaseUpdaterArtifact.InstalledFileName,
        "nssm.exe", "local_manifest.json",
    ];

    /// <summary>They hold nothing of the customer's: an app update mirrors them too.</summary>
    internal static readonly string[] ProgramFolders = ["_internal", "native-code"];

    /// <summary>Shipped with every release, or downloaded again by a new install.</summary>
    private static readonly string[] ReplaceableFiles =
    [
        "RFQ_Application.bat", "RFQ_Application.ps1", "README_Windows.md", "user_manual.md", "run_windows_wrapper.py",
        "cython-verification.json", "config.toml", "setup_database_auto.ps1", ".env.template", "version.txt",
    ];

    private static readonly string[] ReplaceableFolders =
        ["assets", "caddy", "general-models", "harness_kernels", "state", "tutorial_videos", "updates"];

    /// <summary>The parts and CAGE code databases, with the files SQLite and the download keep beside them.</summary>
    private static readonly string[] ReplaceableDatabases = ["parts_database.db", "cage_codes_database.db"];

    private static readonly string[] DataFiles = [".env", "cert.pem", "cert.pem.previous", "key.pem"];

    /// <summary>
    /// Everything the app keeps for the customer. "backups" (the database backups) is left out on purpose: whoever
    /// deletes the database may want them, and the uninstaller says that they stay.
    /// </summary>
    private static readonly string[] DataFolders =
    [
        "pgdata", "pgsql", "backend", "certs", "logs", "parts_list", "placeholder", "user_data",
        "email_access", "email_attachments", "quotations", "rfq_images", "temp", "temp_attachments", "temp_excel", "work_queue_intake",
        // Upload folders of installs from before user_data.
        "documents", "specification_documents", "project_documents", "desk_uploads", "work_instruction_tools",
        "harness_part_models", "harness_physical_models", "simulated_builds",
    ];

    /// <summary>The app's database backups, when there are any.</summary>
    public static string? BackupsFolder(string installPath)
    {
        var path = Path.Combine(installPath, "backups");
        return Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any() ? path : null;
    }

    public static void RemoveProgram(string installPath) =>
        Remove(installPath, ProgramFiles.Concat(ProgramFolders));

    public static void RemoveReplaceable(string installPath)
    {
        var names = ReplaceableFiles.Concat(ReplaceableFolders).ToList();
        foreach (var database in ReplaceableDatabases)
            names.AddRange(Children(installPath, "parts_list", database + "*"));
        // The updater's copies of the program files it replaced.
        names.AddRange(Children(installPath, "backup", "backup_*"));
        names.AddRange(Children(installPath, "backup", "windows_updater_*.exe"));
        Remove(installPath, names);
        RemoveIfEmpty(Path.Combine(installPath, "parts_list"));
        RemoveIfEmpty(Path.Combine(installPath, "backup"));
    }

    public static void RemoveData(string installPath) =>
        Remove(installPath, DataFiles.Concat(DataFolders));

    private static IEnumerable<string> Children(string installPath, string folder, string pattern)
    {
        var path = Path.Combine(installPath, folder);
        return Directory.Exists(path)
            ? Directory.GetFileSystemEntries(path, pattern).Select(entry => Path.Combine(folder, Path.GetFileName(entry)))
            : [];
    }

    /// <summary>Removes what it can, then reports what is still in use.</summary>
    private static void Remove(string installPath, IEnumerable<string> names)
    {
        var failed = new List<string>();
        Exception? cause = null;
        foreach (var name in names)
        {
            try
            {
                RemoveWithRetries(Path.Combine(installPath, name));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add(name);
                cause = ex;
            }
        }

        if (cause is not null)
            throw new IOException(
                $"Windows would not delete {string.Join(", ", failed)} in {installPath}. Close the programs using " +
                $"them and uninstall again. ({cause.Message})", cause);
    }

    /// <summary>A program that was just closed lets go of its files a moment later.</summary>
    private static void RemoveWithRetries(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }
                else if (Directory.Exists(path))
                {
                    ClearReadOnly(path);
                    Directory.Delete(path, recursive: true);
                }

                return;
            }
            catch (Exception ex) when (attempt < 5 && (ex is IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(500));
            }
        }
    }

    private static void ClearReadOnly(string folder)
    {
        var insideOnly = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", insideOnly))
        {
            if (file.IsReadOnly)
                file.IsReadOnly = false;
        }
    }

    private static void RemoveIfEmpty(string folder)
    {
        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
            Directory.Delete(folder);
    }
}
