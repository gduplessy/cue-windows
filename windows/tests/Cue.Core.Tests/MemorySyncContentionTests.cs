// Plan 025 step 3: a vault in a synced Documents folder is read by the sync client while Cue rewrites it. A reader
// that briefly denies writes and deletes stands in for OneDrive; the real client is an operator check.

using Cue.Core.Memory;

namespace Cue.Core.Tests;

public sealed class MemorySyncContentionTests : IDisposable
{
    private readonly string _vault = Directory.CreateTempSubdirectory("cue-sync-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_vault))
        {
            Directory.Delete(_vault, recursive: true);
        }
    }

    [Fact]
    public async Task AWriteWaitsOutAReaderThatHoldsTheFileForHalfASecond()
    {
        var path = Path.Combine(_vault, "note.md");
        await File.WriteAllTextAsync(path, "old");

        using (var hold = new FileHold(path, TimeSpan.FromMilliseconds(500)))
        {
            Assert.True(hold.WaitUntilReady(TimeSpan.FromSeconds(5)));
            MarkdownMemoryStore.WriteBytesAtomic(path, "new"u8.ToArray());
            Assert.True(hold.Stop());
        }

        Assert.Equal("new", await File.ReadAllTextAsync(path));
        Assert.Empty(Directory.GetFiles(_vault, "*.tmp"));
    }

    [Fact]
    public void TwentyUpdatesSurviveAReaderThatHoldsFiles()
    {
        var store = new MarkdownMemoryStore(_vault);
        store.EnsureVaultInitialized("Alex", "Founder");

        using (var reader = new VaultReader(_vault))
        {
            // The updates are quick enough to finish before the reader starts, so wait until it holds a file.
            Assert.True(reader.WaitUntilHolding(TimeSpan.FromSeconds(30)));

            for (var update = 1; update <= 20; update++)
            {
                store.ApplyPatch(new MemoryPatch(entities: new[]
                {
                    new MemoryEntityUpdate(
                        MemoryEntityKind.Org, "Northwind Health",
                        facts: new[] { new MemoryFactUpdate($"Fact number {update} from the call", sourceSpeaker: "you") }),
                }));
            }

            Assert.True(reader.Stop());
        }

        var note = File.ReadAllText(Path.Combine(_vault, "orgs", "northwind-health.md"));
        Assert.NotNull(MarkdownMemoryStore.ParseFrontmatter(note).Frontmatter);
        Assert.Contains("Fact number 20", note, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_vault, "*.tmp", SearchOption.AllDirectories));
    }

    /// <summary>Holds a single file open on a dedicated thread so ThreadPool starvation cannot stretch the hold.</summary>
    private sealed class FileHold : IDisposable
    {
        private readonly ManualResetEventSlim _ready = new();
        private readonly ManualResetEventSlim _cancel = new();
        private readonly Thread _thread;
        private bool _stopped;
        private bool _joined;
        private bool _disposed;

        public FileHold(string path, TimeSpan duration)
        {
            var handle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            _thread = new Thread(() =>
            {
                try
                {
                    _ready.Set();
                    _cancel.Wait(duration);
                }
                finally
                {
                    handle.Dispose();
                }
            })
            {
                IsBackground = true,
                Name = "Cue.MemorySyncContentionTests.FileHold",
            };

            try
            {
                _thread.Start();
            }
            catch
            {
                handle.Dispose();
                _ready.Dispose();
                _cancel.Dispose();
                throw;
            }
        }

        public bool WaitUntilReady(TimeSpan timeout) => _ready.Wait(timeout);

        public bool Stop()
        {
            if (_stopped)
            {
                return _joined;
            }

            _stopped = true;
            _cancel.Set();
            _joined = _thread.Join(TimeSpan.FromSeconds(5));
            return _joined;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (Stop())
            {
                _ready.Dispose();
                _cancel.Dispose();
            }
        }
    }

    /// <summary>Repeatedly reads vault notes on a dedicated thread so ThreadPool load cannot stall releases.</summary>
    private sealed class VaultReader : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly ManualResetEventSlim _holding = new();
        private readonly Thread _thread;
        private bool _stopped;
        private bool _joined;
        private bool _disposed;

        public VaultReader(string vault, int holdMilliseconds = 30, int pauseMilliseconds = 5)
        {
            _thread = new Thread(() =>
            {
                var waitHandle = _stop.Token.WaitHandle;
                while (!_stop.IsCancellationRequested)
                {
                    string[] files;
                    try
                    {
                        files = Directory.GetFiles(vault, "*.md", SearchOption.AllDirectories);
                    }
                    catch (DirectoryNotFoundException)
                    {
                        break;
                    }

                    if (files.Length == 0)
                    {
                        if (waitHandle.WaitOne(pauseMilliseconds))
                        {
                            break;
                        }

                        continue;
                    }

                    foreach (var path in files)
                    {
                        if (_stop.IsCancellationRequested)
                        {
                            break;
                        }

                        try
                        {
                            using var handle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                            _holding.Set();
                            if (waitHandle.WaitOne(holdMilliseconds))
                            {
                                break;
                            }
                        }
                        catch (IOException)
                        {
                            // The file is being swapped right now.
                        }
                        catch (UnauthorizedAccessException)
                        {
                        }

                        if (waitHandle.WaitOne(pauseMilliseconds))
                        {
                            break;
                        }
                    }
                }
            })
            {
                IsBackground = true,
                Name = "Cue.MemorySyncContentionTests.VaultReader",
            };

            try
            {
                _thread.Start();
            }
            catch
            {
                _holding.Dispose();
                _stop.Dispose();
                throw;
            }
        }

        public bool WaitUntilHolding(TimeSpan timeout) => _holding.Wait(timeout);

        public bool Stop()
        {
            if (_stopped)
            {
                return _joined;
            }

            _stopped = true;
            _stop.Cancel();
            _joined = _thread.Join(TimeSpan.FromSeconds(5));
            return _joined;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (Stop())
            {
                _holding.Dispose();
                _stop.Dispose();
            }
        }
    }
}
