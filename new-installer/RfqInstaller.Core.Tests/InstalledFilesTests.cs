using RfqInstaller.Core.Orchestration;
using Xunit;

namespace RfqInstaller.Core.Tests;

public sealed class InstalledFilesTests : IDisposable
{
    private static readonly string[] Downloads =
    [
        "RFQ_Application.bat", ".env.template", "assets/supplier-logos/a.png", "general-models/speech/model.bin", "caddy/data/lock",
        "harness_kernels/kernel.dll", "updates/app.zip", "parts_list/parts_database.db", "parts_list/parts_database.db-wal",
        "parts_list/parts_database.db.source.sha256", "parts_list/cage_codes_database.db",
        "backup/backup_20261201_100000/RFQ_Application.exe", "backup/windows_updater_20261201_100000.exe",
    ];

    private static readonly string[] CustomerData =
    [
        ".env", "cert.pem", "key.pem", "pgdata/PG_VERSION", "pgsql/bin/pg_ctl.exe", "backend/main/user_config.yaml",
        "user_data/documents/drawing.pdf", "quotations/customer.xlsx", "email_attachments/a.pdf", "placeholder/profile-pictures/a.png",
        "logs/app.log",
    ];

    private static readonly string[] NotOurs =
        ["notes.txt", "another-folder/notes.txt", "parts_list/our-prices.csv", "backup/our-files.zip"];

    private const string DatabaseBackup = "backups/2026-12-01.dump";

    private readonly string _root = Directory.CreateTempSubdirectory("rfq-installed-files-").FullName;

    public InstalledFilesTests()
    {
        foreach (var name in Downloads.Concat(CustomerData).Concat(NotOurs).Append(DatabaseBackup))
        {
            var path = Path.Combine(_root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, name);
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void WhatANewInstallDownloadsAgainIsRemovedAndTheCustomersFilesStay()
    {
        InstalledFiles.RemoveReplaceable(_root);
        InstalledFiles.RemoveReplaceable(_root);

        Assert.All(Downloads, name => Assert.False(File.Exists(Path.Combine(_root, name)), name));
        AssertKept(CustomerData.Concat(NotOurs).Append(DatabaseBackup));
        Assert.False(Directory.Exists(Path.Combine(_root, "assets")));
    }

    [Fact]
    public void DeletingTheDataTakesTheLicenseKeyAndDocumentsAndLeavesBackupsAndFilesThatAreNotOurs()
    {
        File.Delete(Path.Combine(_root, "parts_list", "our-prices.csv"));
        File.SetAttributes(Path.Combine(_root, "user_data", "documents", "drawing.pdf"), FileAttributes.ReadOnly);

        InstalledFiles.RemoveReplaceable(_root);
        InstalledFiles.RemoveData(_root);

        Assert.All(CustomerData, name => Assert.False(File.Exists(Path.Combine(_root, name)), name));
        AssertKept(["notes.txt", "another-folder/notes.txt", "backup/our-files.zip", DatabaseBackup]);
        Assert.Equal(["another-folder", "backup", "backups", "notes.txt"],
            Directory.GetFileSystemEntries(_root).Select(Path.GetFileName).Order());
        Assert.Equal(Path.Combine(_root, "backups"), InstalledFiles.BackupsFolder(_root));
    }

    [Fact]
    public void AFileInUseIsNamedAndTheRestIsStillRemoved()
    {
        using (File.Open(Path.Combine(_root, "assets", "supplier-logos", "a.png"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var error = Assert.Throws<IOException>(() => InstalledFiles.RemoveReplaceable(_root));
            Assert.Contains("assets", error.Message);
            Assert.DoesNotContain("general-models", error.Message);
        }

        Assert.False(Directory.Exists(Path.Combine(_root, "general-models")));
    }

    [Fact]
    public void AnEmptyBackupsFolderIsNotMentioned()
    {
        File.Delete(Path.Combine(_root, DatabaseBackup));

        Assert.Null(InstalledFiles.BackupsFolder(_root));
    }

    private void AssertKept(IEnumerable<string> names) =>
        Assert.All(names, name => Assert.Equal(name, File.ReadAllText(Path.Combine(_root, name))));
}
