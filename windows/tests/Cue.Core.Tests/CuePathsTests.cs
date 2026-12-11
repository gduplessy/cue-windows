using Cue.Core.Models;
using Cue.Core.Platform;

namespace Cue.Core.Tests;

[CollectionDefinition(nameof(CuePathsTests), DisableParallelization = true)]
[Collection(nameof(CuePathsTests))]
public sealed class CuePathsTests
{
    [Fact]
    public void ExpandTildeExpandsHomePrefixesAndRespectsHomeOverride()
    {
        var originalHome = CuePaths.Home;
        try
        {
            const string fakeHome = @"C:\Users\cue-test-home";
            CuePaths.Home = () => fakeHome;

            Assert.Equal(fakeHome, CuePaths.ExpandTilde("~"));
            Assert.Equal(Path.Join(fakeHome, "a"), CuePaths.ExpandTilde("~/a"));
            Assert.Equal(Path.Join(fakeHome, "a"), CuePaths.ExpandTilde(@"~\a"));
            Assert.Equal("~other/a", CuePaths.ExpandTilde("~other/a"));
            Assert.Equal(@"C:\abs\path", CuePaths.ExpandTilde(@"C:\abs\path"));
            Assert.Equal("", CuePaths.ExpandTilde(""));
        }
        finally
        {
            CuePaths.Home = originalHome;
        }
    }

    [Fact]
    public void DefaultExportAndMemoryDirectoriesUseLocalAppData()
    {
        var originalLocalAppData = CuePaths.LocalAppData;
        var originalDocuments = CuePaths.Documents;
        try
        {
            const string fakeLocal = @"C:\Users\alice\AppData\Local";
            const string fakeDocs = @"C:\Users\alice\Documents";
            CuePaths.LocalAppData = () => fakeLocal;
            CuePaths.Documents = () => fakeDocs;

            Assert.Equal(3, AppSettings.CurrentSettingsVersion);
            Assert.Equal(Path.Combine(fakeLocal, "Cue", "Calls"), AppSettings.DefaultExportDirectory);
            Assert.Equal(Path.Combine(fakeLocal, "Cue", "Memory"), AppSettings.DefaultMemoryDirectory);
            Assert.Equal(AppSettings.DefaultExportDirectory, AppSettings.Default.ExportDirectory);
            Assert.Equal(AppSettings.DefaultMemoryDirectory, AppSettings.Default.MemoryDirectory);
            Assert.Equal(Path.Combine(fakeDocs, "Cue Calls"), AppSettings.LegacyDocumentsExportDirectory);
            Assert.Equal(Path.Combine(fakeDocs, "Cue Calls", "Memory"), AppSettings.LegacyDocumentsMemoryDirectory);
        }
        finally
        {
            CuePaths.LocalAppData = originalLocalAppData;
            CuePaths.Documents = originalDocuments;
        }
    }

    [Fact]
    public void StorageErrorFormatterDescribesControlledFolderAccessAndGenericErrors()
    {
        const string target = @"C:\Users\alice\Documents\Cue Calls";

        var fromNotFound = StorageErrorFormatter.DescribeWriteFailure(
            target,
            new FileNotFoundException("Could not find file."));
        Assert.Contains(target, fromNotFound, StringComparison.Ordinal);
        Assert.Contains("Controlled Folder Access", fromNotFound, StringComparison.Ordinal);
        Assert.Contains("Windows Security", fromNotFound, StringComparison.Ordinal);

        var fromAccessDenied = StorageErrorFormatter.DescribeWriteFailure(
            target,
            new UnauthorizedAccessException("Access to the path is denied."));
        Assert.Equal(fromNotFound, fromAccessDenied);

        var fromGenericIo = StorageErrorFormatter.DescribeWriteFailure(
            target,
            new IOException("There is not enough space on the disk."));
        Assert.Equal("There is not enough space on the disk.", fromGenericIo);
    }
}
