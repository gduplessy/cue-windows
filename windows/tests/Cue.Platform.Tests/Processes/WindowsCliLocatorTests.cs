using Cue.Platform.Windows.Processes;

namespace Cue.Platform.Tests.Processes;

public sealed class WindowsCliLocatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"cue-locator-{Guid.NewGuid():N}");

    public WindowsCliLocatorTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Write(string relativePath, string content = "")
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private WindowsCliLocator Locator(params string[] hits) =>
        new(() => Path.Combine(_root, "home"), name => name == "node" ? [] : hits);

    [Theory]
    [InlineData("")]
    [InlineData(".cmd")]
    [InlineData(".ps1")]
    public void NpmShimResolvesToNodeAndScript(string hitExtension)
    {
        var script = Write(@"npm\node_modules\x\cli.js");
        Write(@"npm\tool.cmd", "@ECHO off\r\n\"%_prog%\"  \"%dp0%\\node_modules\\x\\cli.js\" %*\r\n");
        Write(@"npm\tool");
        Write(@"npm\tool.ps1");
        var node = Write(@"npm\node.exe");
        var shim = Path.Combine(_root, "npm", "tool" + hitExtension);

        var resolved = Locator(shim).Resolve("tool");

        Assert.NotNull(resolved);
        Assert.Equal(node, resolved.Executable);
        Assert.Equal([script], resolved.PrefixArgs);
        Assert.Equal(shim, resolved.InstalledPath);
    }

    [Fact]
    public void KnownEntryIsUsedWhenTheShimCannotBeParsed()
    {
        var script = Write(@"npm\node_modules\@openai\codex\bin\codex.js");
        var node = Write(@"npm\node.exe");
        var shim = Write(@"npm\codex");

        var resolved = Locator(shim).Resolve("codex");

        Assert.Equal(node, resolved!.Executable);
        Assert.Equal([script], resolved.PrefixArgs);
    }

    [Fact]
    public void LocalBinExecutableWinsOverWhereHits()
    {
        var local = Write(@"home\.local\bin\tool.exe");
        var other = Write(@"other\tool.exe");

        var resolved = Locator(other).Resolve("tool");

        Assert.Equal(local, resolved!.Executable);
        Assert.Empty(resolved.PrefixArgs);
    }

    [Fact]
    public void OverridePathWinsAndAMissingOverrideFallsBack()
    {
        var local = Write(@"home\.local\bin\tool.exe");
        var custom = Write(@"custom\tool.exe");

        Assert.Equal(custom, Locator().Resolve("tool", $"  {custom}  ")!.Executable);
        Assert.Equal(custom, Locator().Resolve("tool", @"~\..\custom\tool.exe")!.Executable);
        Assert.Equal(local, Locator().Resolve("tool", Path.Combine(_root, "missing.exe"))!.Executable);
    }

    [Fact]
    public void UnresolvableReturnsNull()
    {
        var shimWithoutEntry = Write(@"npm\tool.cmd", "@ECHO off");

        Assert.Null(Locator(shimWithoutEntry, Path.Combine(_root, "missing.exe")).Resolve("tool"));
    }

    [Fact]
    public void WhereExeFindsSystemExecutables()
    {
        var resolved = new WindowsCliLocator().Resolve("whoami");

        Assert.NotNull(resolved);
        Assert.EndsWith("whoami.exe", resolved.Executable, StringComparison.OrdinalIgnoreCase);
    }
}
