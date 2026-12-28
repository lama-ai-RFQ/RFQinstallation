namespace RfqInstaller.Core.Config;

/// <summary>
/// How much free disk space an install needs. Measured on v3.12.486: the install folder grows to 21 GB, 12 GB
/// of it the parts database that the app unpacks after Setup is done; a new install over a kept parts
/// database took 10 GB at its peak; the downloads take about 6 GB of the temporary folder.
/// </summary>
public static class DiskSpace
{
    public const int InstallGb = 25;
    private const int ReinstallGb = 12;
    private const int DownloadGb = 8;
    private const long Gb = 1L << 30;

    /// <summary>What to tell the user when a drive has too little free space, or null when there is enough.</summary>
    public static string? Shortage(string installPath) =>
        Shortage(installPath, Path.GetTempPath(), FreeBytes,
            hasPartsDatabase: File.Exists(Path.Combine(installPath, "parts_list", "parts_database.db")));

    internal static string? Shortage(
        string installPath, string temporaryPath, Func<string, long?> freeBytes, bool hasPartsDatabase)
    {
        var drive = Path.GetPathRoot(Path.GetFullPath(installPath))!;
        var needed = hasPartsDatabase ? ReinstallGb : InstallGb;
        if (freeBytes(drive) is { } free && free < needed * Gb)
            return $"RFQ Application needs about {needed} GB of free space on drive {Name(drive)}, which has {Describe(free)} free.";

        var temporaryDrive = Path.GetPathRoot(Path.GetFullPath(temporaryPath))!;
        if (!string.Equals(temporaryDrive, drive, StringComparison.OrdinalIgnoreCase)
            && freeBytes(temporaryDrive) is { } temporaryFree && temporaryFree < DownloadGb * Gb)
            return $"Setup keeps its downloads on drive {Name(temporaryDrive)} until it is done and needs about {DownloadGb} GB " +
                   $"of free space there. It has {Describe(temporaryFree)} free.";
        return null;
    }

    private static string Name(string root) => root.TrimEnd('\\', '/');

    private static string Describe(long bytes) =>
        bytes < Gb ? "less than 1 GB" : $"{bytes / Gb} GB";

    /// <summary>Null when Windows can't say, as for a network share.</summary>
    private static long? FreeBytes(string root)
    {
        try
        {
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
