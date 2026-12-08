// Plan 025 step 3: a vault in a synced Documents folder is read by the sync client while Cue rewrites it. A reader
// that briefly denies writes and deletes stands in for OneDrive; the real client is an operator check.

using Cue.Core.Memory;

namespace Cue.Core.Tests;

public sealed class MemorySyncContentionTests : IDisposable
{
    private readonly string _vault = Directory.CreateTempSubdirectory("cue-sync-").FullName;

    public void Dispose() => Directory.Delete(_vault, recursive: true);

    [Fact]
    public async Task TwentyUpdatesSurviveAReaderThatHoldsFiles()
    {
        var store = new MarkdownMemoryStore(_vault);
        store.EnsureVaultInitialized("Alex", "Founder");
        using var stop = new CancellationTokenSource();
        var holds = 0;
        var reader = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                foreach (var path in Directory.GetFiles(_vault, "*.md", SearchOption.AllDirectories))
                {
                    try
                    {
                        using var handle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                        holds++;
                        await Task.Delay(30);
                    }
                    catch (IOException)
                    {
                        // The file is being swapped right now.
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                    await Task.Delay(5);
                }
            }
        });

        for (var update = 1; update <= 20; update++)
        {
            store.ApplyPatch(new MemoryPatch(entities: new[]
            {
                new MemoryEntityUpdate(
                    MemoryEntityKind.Org, "Northwind Health",
                    facts: new[] { new MemoryFactUpdate($"Fact number {update} from the call", sourceSpeaker: "you") }),
            }));
        }
        await stop.CancelAsync();
        await reader;

        Assert.True(holds > 0, "the reader never got a handle");
        var note = File.ReadAllText(Path.Combine(_vault, "orgs", "northwind-health.md"));
        Assert.NotNull(MarkdownMemoryStore.ParseFrontmatter(note).Frontmatter);
        Assert.Contains("Fact number 20", note, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_vault, "*.tmp", SearchOption.AllDirectories));
    }
}
