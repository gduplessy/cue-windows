// Plan 025 step 3: a vault in a synced Documents folder is read by the sync client while Cue rewrites it. A reader
// that briefly denies writes and deletes stands in for OneDrive; the real client is an operator check.

using Cue.Core.Memory;

namespace Cue.Core.Tests;

public sealed class MemorySyncContentionTests : IDisposable
{
    private readonly string _vault = Directory.CreateTempSubdirectory("cue-sync-").FullName;

    public void Dispose() => Directory.Delete(_vault, recursive: true);

    [Fact]
    public async Task AWriteWaitsOutAReaderThatHoldsTheFileForHalfASecond()
    {
        var path = Path.Combine(_vault, "note.md");
        await File.WriteAllTextAsync(path, "old");
        var handle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = Task.Run(async () =>
        {
            await Task.Delay(500);
            await handle.DisposeAsync();
        });

        MarkdownMemoryStore.WriteBytesAtomic(path, "new"u8.ToArray());

        await release;
        Assert.Equal("new", await File.ReadAllTextAsync(path));
        Assert.Empty(Directory.GetFiles(_vault, "*.tmp"));
    }

    [Fact]
    public async Task TwentyUpdatesSurviveAReaderThatHoldsFiles()
    {
        var store = new MarkdownMemoryStore(_vault);
        store.EnsureVaultInitialized("Alex", "Founder");
        using var stop = new CancellationTokenSource();
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                foreach (var path in Directory.GetFiles(_vault, "*.md", SearchOption.AllDirectories))
                {
                    try
                    {
                        using var handle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                        holding.TrySetResult();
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

        // The updates are quick enough to finish before the reader starts, so wait until it holds a file.
        await holding.Task.WaitAsync(TimeSpan.FromSeconds(30));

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

        var note = File.ReadAllText(Path.Combine(_vault, "orgs", "northwind-health.md"));
        Assert.NotNull(MarkdownMemoryStore.ParseFrontmatter(note).Frontmatter);
        Assert.Contains("Fact number 20", note, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_vault, "*.tmp", SearchOption.AllDirectories));
    }
}
