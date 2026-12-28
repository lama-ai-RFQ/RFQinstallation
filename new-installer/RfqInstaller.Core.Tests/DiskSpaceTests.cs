using RfqInstaller.Core.Config;
using Xunit;

namespace RfqInstaller.Core.Tests;

public class DiskSpaceTests
{
    private const long Gb = 1L << 30;

    [Theory]
    [InlineData(100, 100, false, null)]
    [InlineData(20, 100, false, "drive D:, which has 20 GB free")]
    [InlineData(20, 100, true, null)] // Its parts database is there already.
    [InlineData(5, 100, true, "about 12 GB of free space on drive D:")]
    [InlineData(100, 3, false, "downloads on drive C:")]
    public void NamesTheDriveThatIsTooFull(int installFree, int temporaryFree, bool hasPartsDatabase, string? expected)
    {
        var shortage = DiskSpace.Shortage(@"D:\RFQ Application", @"C:\Users\anna\AppData\Local\Temp",
            root => (root == @"D:\" ? installFree : temporaryFree) * Gb, hasPartsDatabase);

        if (expected is null)
            Assert.Null(shortage);
        else
            Assert.Contains(expected, shortage);
    }

    [Fact]
    public void ADriveWindowsCannotMeasureIsNotReported()
    {
        Assert.Null(DiskSpace.Shortage(@"\\server\share\RFQ", @"C:\Temp",
            root => root == @"C:\" ? 100 * Gb : null, hasPartsDatabase: false));
    }
}
