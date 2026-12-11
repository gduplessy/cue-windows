using System.ComponentModel;
using System.Diagnostics;
using Cue.Platform.Windows.Shell;

namespace Cue.Platform.Tests.Shell;

public sealed class LinkLauncherTests
{
    private const string Existing = @"C:\x.pdf";

    private static LinkLauncher Launcher(List<ProcessStartInfo>? started = null) => new(
        path => path is Existing or @"C:\tool.lnk" or @"C:\setup.exe" or @"C:\Users\foo" or @"C:\" or "C:",
        info => started?.Add(info));

    [Theory]
    [InlineData("https://example.com/a?b=c", LinkAction.Open)]
    [InlineData("http://example.com", LinkAction.Open)]
    [InlineData("mailto:sam@example.com?subject=Recap", LinkAction.Open)]
    [InlineData("mailto:sam@example.com?attach=C:\\secrets.txt", LinkAction.CopyOnly)]
    [InlineData("mailto:sam@example.com?%61ttach=C:\\secrets.txt", LinkAction.CopyOnly)]
    [InlineData("https://example.com/setup.exe", LinkAction.CopyOnly)]
    [InlineData("https://example.com/setup%2Eexe", LinkAction.CopyOnly)]
    [InlineData("https://example.com/run.PS1?x=1", LinkAction.CopyOnly)]
    [InlineData("https://example.com/app.msix", LinkAction.CopyOnly)]
    [InlineData("https://example.com/app.msixbundle", LinkAction.CopyOnly)]
    [InlineData("https://example.com/disk.iso", LinkAction.CopyOnly)]
    [InlineData("https://example.com/script.wsf", LinkAction.CopyOnly)]
    [InlineData("https://example.com/keys.reg", LinkAction.CopyOnly)]
    [InlineData("https://example.com/lib.dll", LinkAction.CopyOnly)]
    [InlineData("https://example.com/tool.jar", LinkAction.CopyOnly)]
    [InlineData("file:///C:/x.pdf", LinkAction.Reveal)]
    [InlineData("file:///C:/", LinkAction.CopyOnly)]
    [InlineData("file:///C:/missing.pdf", LinkAction.CopyOnly)]
    [InlineData("file://server/share/x", LinkAction.CopyOnly)]
    [InlineData("file:////server/share/x", LinkAction.CopyOnly)]
    [InlineData("file:///C:/x.pdf:stream", LinkAction.CopyOnly)]
    [InlineData("ms-msdt:/id PCWDiagnostic", LinkAction.CopyOnly)]
    [InlineData("search-ms:query=x&crumb=location:\\\\evil", LinkAction.CopyOnly)]
    [InlineData("javascript:alert(1)", LinkAction.CopyOnly)]
    [InlineData("notion://page/abc", LinkAction.CopyOnly)]
    [InlineData("C:\\x.pdf", LinkAction.Reveal)]
    [InlineData("C:\\missing.lnk", LinkAction.CopyOnly)]
    [InlineData("C:tool.lnk", LinkAction.CopyOnly)]
    [InlineData("\\\\?\\C:\\x.pdf", LinkAction.CopyOnly)]
    [InlineData("\\\\server\\share\\tool.lnk", LinkAction.CopyOnly)]
    [InlineData("", LinkAction.CopyOnly)]
    public void DecidesByScheme(string url, LinkAction expected) =>
        Assert.Equal(expected, Launcher().Decide(url));

    /// <summary>A local executable or shortcut may be shown in Explorer, never run.</summary>
    [Theory]
    [InlineData("file:///C:/tool.lnk")]
    [InlineData("C:\\tool.lnk")]
    [InlineData("file:///C:/setup.exe")]
    public void LocalProgramsAreOnlyRevealed(string url)
    {
        var started = new List<ProcessStartInfo>();

        Assert.Equal(LinkAction.Reveal, Launcher(started).Launch(url));

        var info = Assert.Single(started);
        Assert.EndsWith(@"\explorer.exe", info.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("/select,\"C:\\", info.Arguments, StringComparison.Ordinal);
        Assert.False(info.UseShellExecute);
    }

    [Fact]
    public void WebLinksGoToTheShellAsOneEscapedAddress()
    {
        var started = new List<ProcessStartInfo>();

        Assert.Equal(LinkAction.Open, Launcher(started).Launch("https://example.com/a b\" --flag"));

        var info = Assert.Single(started);
        Assert.True(info.UseShellExecute);
        Assert.Empty(info.Arguments);
        Assert.DoesNotContain(" ", info.FileName, StringComparison.Ordinal);
        Assert.DoesNotContain("\"", info.FileName, StringComparison.Ordinal);
    }

    [Fact]
    public void NothingStartsForARefusedLink()
    {
        var started = new List<ProcessStartInfo>();

        Assert.Equal(LinkAction.CopyOnly, Launcher(started).Launch("ms-msdt:x"));

        Assert.Empty(started);
    }

    [Fact]
    public void DirectoryUriTrimsTrailingBackslashWhenRevealing()
    {
        var started = new List<ProcessStartInfo>();

        Assert.Equal(LinkAction.Reveal, Launcher(started).Launch("file:///C:/Users/foo/"));

        var info = Assert.Single(started);
        Assert.Equal("/select,\"C:\\Users\\foo\"", info.Arguments);
    }

    [Fact]
    public void AFailedStartFallsBackToCopying()
    {
        var launcher = new LinkLauncher(_ => true, _ => throw new Win32Exception(1155));

        Assert.Equal(LinkAction.CopyOnly, launcher.Launch("https://example.com"));
    }
}
