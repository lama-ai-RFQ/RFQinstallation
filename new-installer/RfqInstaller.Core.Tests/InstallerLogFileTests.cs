using RfqInstaller.Core.Diagnostics;
using Xunit;

namespace RfqInstaller.Core.Tests;

public sealed class InstallerLogFileTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rfq-installer-log-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void EveryAccountWritesToTheSharedFolder()
    {
        var folder = InstallerLogFile.PickFolder(_root, Path.Combine(_root, "user"));

        Assert.Equal(Path.Combine(_root, "RFQ Application Setup"), folder);
        Assert.True(File.Exists(Path.Combine(folder, "installer.log")));
    }

    [Fact]
    public void TheUsersOwnFolderIsUsedWhereTheSharedOneCannotBeWritten()
    {
        var notAFolder = Path.Combine(_root, "file");
        File.WriteAllText(notAFolder, "");
        var user = Path.Combine(_root, "user");

        Assert.Equal(Path.Combine(user, "RFQ Application Setup"), InstallerLogFile.PickFolder(notAFolder, user));
    }
}
