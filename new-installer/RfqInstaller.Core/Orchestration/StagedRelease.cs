namespace RfqInstaller.Core.Orchestration;

/// <summary>
/// Puts an unpacked release in place of the installed one, or changes nothing.
/// </summary>
internal static class StagedRelease
{
    /// <summary>
    /// The folders that hold only the program are replaced whole. Copied over, they kept what earlier
    /// releases left in them: after an update that stopped halfway, part of a removed library made the app
    /// exit at every start, and Repair did not help (2026-12-31). Everything else is replaced file by file,
    /// because those folders hold the customer's files too.
    /// </summary>
    public static void Install(string stagingRoot, string installPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var previousRoot = PreviousRoot(stagingRoot);
        var undo = new Stack<Action>();
        try
        {
            foreach (var name in InstalledFiles.ProgramFolders.Where(name => Directory.Exists(Path.Combine(stagingRoot, name))))
            {
                Replace(Path.Combine(stagingRoot, name), Path.Combine(installPath, name), Path.Combine(previousRoot, name), undo);
            }

            foreach (var staged in Directory.EnumerateFiles(stagingRoot, "*", SearchOption.AllDirectories).ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(stagingRoot, staged);
                Replace(staged, Path.Combine(installPath, relative), Path.Combine(previousRoot, relative), undo);
            }

            foreach (var folder in Directory.EnumerateDirectories(stagingRoot, "*", SearchOption.AllDirectories))
            {
                Directory.CreateDirectory(Path.Combine(installPath, Path.GetRelativePath(stagingRoot, folder)));
            }
        }
        catch
        {
            while (undo.TryPop(out var back))
            {
                try
                {
                    back();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The rest is still put back, and the first error is the one to report.
                }
            }

            throw;
        }
    }

    /// <summary>Removes what the run unpacked and what it replaced.</summary>
    public static void CleanUp(string stagingRoot)
    {
        Discard(stagingRoot);
        Discard(PreviousRoot(stagingRoot));
        try
        {
            Directory.Delete(Path.GetDirectoryName(stagingRoot)!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Something in it is still in use: the next run clears it.
        }
    }

    private static string PreviousRoot(string stagingRoot) => stagingRoot + "-previous";

    /// <summary>Deletes a staging folder. What a program still holds stays until the next run: it is no reason to fail.</summary>
    public static void Discard(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // Moves within one volume: nothing is copied, and a moved file keeps its permissions (see CreateStagingRoot).
    private static void Replace(string staged, string installed, string previous, Stack<Action> undo)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
        if (Path.Exists(installed))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(previous)!);
            Move(installed, previous);
            undo.Push(() => Move(previous, installed));
        }

        Move(staged, installed);
        undo.Push(() => Move(installed, staged));
    }

    /// <summary>A program that was just closed, or a virus scanner, lets go of a file a moment later.</summary>
    private static void Move(string from, string to)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(from))
                    Directory.Move(from, to);
                else
                    File.Move(from, to);
                return;
            }
            catch (Exception ex) when (attempt < 10 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(500));
            }
        }
    }
}
