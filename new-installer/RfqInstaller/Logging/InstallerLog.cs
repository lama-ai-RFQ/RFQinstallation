using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Markup;
using RfqInstaller.Core.Diagnostics;

namespace RfqInstaller.Logging;

/// <summary>
/// Append-only log of installs and repairs: when each started, and how it ended. Unexpected
/// failures always go here so a silent UI crash cannot happen again without a record on disk.
/// </summary>
public static class InstallerLog
{
    /// <inheritdoc cref="InstallerLogFile.Folder"/>
    public static string LogDirectory => InstallerLogFile.Folder;

    public static string LogPath => InstallerLogFile.FilePath;

    /// <summary>Never throws: a log someone holds open must not stop an install or a repair.</summary>
    public static string Write(string context, Exception? exception = null, string? extra = null)
    {
        var body = BuildEntry(context, exception, extra);
        try
        {
            Directory.CreateDirectory(LogDirectory);
            File.AppendAllText(LogPath, body);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The copy below may still be written.
        }

        // Next to Setup only when something went wrong, so a normal run leaves no crash.log behind.
        if (exception is not null)
        {
            try
            {
                File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "crash.log"), body);
            }
            catch
            {
                // BaseDirectory may be locked or read-only; LogPath is the canonical copy.
            }
        }

        return LogPath;
    }

    public static string FormatUserDetail(Exception exception)
    {
        var root = Unwrap(exception);
        var detail = $"{root.GetType().Name}: {root.Message}";

        if (!ReferenceEquals(root, exception) && !string.IsNullOrWhiteSpace(exception.Message)
            && !string.Equals(exception.Message, root.Message, StringComparison.Ordinal))
        {
            detail += $"{Environment.NewLine}{Environment.NewLine}{exception.GetType().Name}: {exception.Message}";
        }

        return detail;
    }

    public static Exception Unwrap(Exception exception)
    {
        var current = exception;
        while (current.InnerException is not null && current is XamlParseException or TargetInvocationException or AggregateException)
        {
            current = current is AggregateException aggregate
                ? aggregate.InnerException ?? aggregate.Flatten().InnerExceptions[0]
                : current.InnerException;
        }

        return current;
    }

    public static void TryOpenLog()
    {
        try
        {
            if (!File.Exists(LogPath))
            {
                return;
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(LogPath)
            {
                UseShellExecute = true
            });
        }
        catch
        {
            // Opening the log is best-effort; the path is still shown on the error page.
        }
    }

    private static string BuildEntry(string context, Exception? exception, string? extra)
    {
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}");
        sb.AppendLine($"Context: {context}");
        sb.AppendLine($"App: {AppContext.BaseDirectory}");
        sb.AppendLine($"Version: {Assembly.GetExecutingAssembly().GetName().Version}");
        sb.AppendLine($"OS: {Environment.OSVersion}");
        sb.AppendLine($"64-bit process: {Environment.Is64BitProcess}");

        if (!string.IsNullOrWhiteSpace(extra))
        {
            sb.AppendLine();
            sb.AppendLine(extra);
        }

        if (exception is not null)
        {
            sb.AppendLine();
            sb.AppendLine(exception.ToString());
        }

        sb.AppendLine();
        return sb.ToString();
    }
}
