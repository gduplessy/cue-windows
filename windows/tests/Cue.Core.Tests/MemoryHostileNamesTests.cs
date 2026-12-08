// Plan 025 security review: entity names reach the vault from model output about untrusted call audio, so the whole
// path (reply JSON -> patch -> files) is attacked here, beyond the path-guard cases of plan 013.

using Cue.Core.Agents;
using Cue.Core.Memory;

namespace Cue.Core.Tests;

public sealed class MemoryHostileNamesTests : IDisposable
{
    private static readonly string[] HostileNames =
    [
        @"..\..\..\Start Menu\Programs\Startup\run",
        @"C:\Windows\System32\drivers\etc\hosts",
        @"\\attacker.example\share\loot",
        "%APPDATA%/../../evil",
        "$(Remove-Item -Recurse ~)",
        "notes.md::$DATA",
        "COM1.report",
        "invoice\u202Efdp.exe",
        "payload\u0000.ps1",
        "trailing dots and spaces . . .",
        "file:///C:/x",
        "｡｡/｡｡/fullwidth",
    ];

    private static readonly string[] Kinds = ["person", "org", "topic", @"..\kind"];

    private readonly string _root = Directory.CreateTempSubdirectory("cue-hostile-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void HostileEntityNamesStayInsideTheVault()
    {
        var vault = Path.Combine(_root, "vault");
        var store = new MarkdownMemoryStore(vault);
        var entities = HostileNames.SelectMany(name => Kinds.Select(kind => new
        {
            kind,
            name,
            facts = Enumerable.Repeat(new { fact = "Said on the call", source_speaker = "you" }, 1),
        }));
        var reply = System.Text.Json.JsonSerializer.Serialize(new { entities });
        var patch = PromptTemplates.DecodeJSON<MemoryPatch>(reply);
        Assert.NotNull(patch);

        var result = store.ApplyPatch(patch, callTitle: @"..\..\title");

        Assert.NotNull(result);
        // Nothing beside the vault: the only entry of the sandbox is the vault itself.
        Assert.Equal([vault], Directory.GetFileSystemEntries(_root));
        var files = Directory.GetFiles(vault, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(vault, f).Replace('\\', '/'))
            .ToList();
        var notes = files.Where(f => f.Contains('/', StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(notes);
        Assert.All(notes, f => Assert.Matches("^(people|orgs|topics)/[a-z0-9][a-z0-9-]*\\.md$", f));
        Assert.All(files, f => Assert.True(f.EndsWith(".md", StringComparison.Ordinal) || f.StartsWith(".cue-", StringComparison.Ordinal), f));
    }
}
