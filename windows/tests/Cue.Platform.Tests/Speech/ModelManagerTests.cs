using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using Cue.Speech;
using Cue.Speech.Models;

namespace Cue.Platform.Tests.Speech;

public sealed class ModelManagerTests : IDisposable
{
    private const string Id = "tiny";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cue-models-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] _content = RandomNumberGenerator.GetBytes(200_000);
    private readonly FileServer _server;

    public ModelManagerTests()
    {
        _server = new FileServer(_content);
    }

    public void Dispose()
    {
        _server.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private ModelManager Manager(long? size = null, string? sha256 = null) => new(
        _root,
        manifest:
        [
            new ModelDefinition(Id,
            [
                new ModelFile(
                    "model.bin",
                    _server.Url,
                    size ?? _content.Length,
                    sha256 ?? Convert.ToHexStringLower(SHA256.HashData(_content))),
            ]),
        ]);

    private string Installed => Path.Combine(_root, Id, "model.bin");

    private string Staging => Path.Combine(_root, Id + ".partial");

    [Fact]
    public async Task DownloadInstallsVerifiedModelAndIsIdempotent()
    {
        using var manager = Manager();
        Assert.Equal(ModelState.NotInstalled, manager.GetStatus(Id).State);
        var progress = new RecordingProgress();

        await manager.DownloadAsync(Id, progress);
        await manager.DownloadAsync(Id);

        Assert.Equal(new ModelStatus(ModelState.Ready, 100), manager.GetStatus(Id));
        Assert.Equal(_content, File.ReadAllBytes(Installed));
        Assert.False(Directory.Exists(Staging));
        Assert.Equal(100, progress.Updates[^1].Percent);
        Assert.Equal(1, _server.Requests);
        Assert.True(await manager.VerifyAsync(Id));
    }

    [Fact]
    public async Task InterruptedDownloadResumesWithRange()
    {
        using var manager = Manager();
        _server.CutNextResponseAfter = 50_000;

        await Assert.ThrowsAnyAsync<Exception>(() => manager.DownloadAsync(Id));
        var partial = new FileInfo(Path.Combine(Staging, "model.bin")).Length;
        Assert.InRange(partial, 1, _content.Length - 1);
        Assert.Equal(ModelState.NotInstalled, manager.GetStatus(Id).State);

        await manager.DownloadAsync(Id);

        Assert.Equal(partial, _server.LastRangeStart);
        Assert.Equal(_content, File.ReadAllBytes(Installed));
        Assert.Equal(ModelState.Ready, manager.GetStatus(Id).State);
    }

    [Fact]
    public async Task ServerWithoutRangeSupportRestartsFromZero()
    {
        using var manager = Manager();
        Directory.CreateDirectory(Staging);
        File.WriteAllBytes(Path.Combine(Staging, "model.bin"), new byte[1000]);
        _server.IgnoreRange = true;

        await manager.DownloadAsync(Id);

        Assert.Equal(_content, File.ReadAllBytes(Installed));
    }

    [Fact]
    public async Task HashMismatchIsCorruptAndDeletesPartialFiles()
    {
        using var manager = Manager(sha256: new string('0', 64));

        await Assert.ThrowsAsync<ModelIntegrityException>(() => manager.DownloadAsync(Id));

        Assert.Equal(ModelState.Corrupt, manager.GetStatus(Id).State);
        Assert.False(Directory.Exists(Staging));
        Assert.False(Directory.Exists(Path.Combine(_root, Id)));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task SizeMismatchIsCorrupt(int difference)
    {
        using var manager = Manager(size: _content.Length + difference);

        await Assert.ThrowsAsync<ModelIntegrityException>(() => manager.DownloadAsync(Id));

        Assert.Equal(ModelState.Corrupt, manager.GetStatus(Id).State);
        Assert.False(Directory.Exists(Staging));
    }

    [Fact]
    public void WrongSizedInstalledFileIsCorrupt()
    {
        using var manager = Manager();
        Directory.CreateDirectory(Path.Combine(_root, Id));
        File.WriteAllBytes(Installed, [1, 2, 3]);

        Assert.Equal(ModelState.Corrupt, manager.GetStatus(Id).State);
    }

    [Fact]
    public async Task EngineReportsMissingModelInsteadOfLoading()
    {
        await using var engine = new SherpaTranscriptionEngine(new SpeechOptions { ModelsRoot = _root });

        await Assert.ThrowsAsync<SpeechModelUnavailableException>(() => engine.LoadAsync());
    }

    [Fact]
    public async Task DisposeDuringCancelledDownloadDoesNotThrowObjectDisposed()
    {
        using var handler = new BlockingHttpMessageHandler();
        using var http = new HttpClient(handler);
        var manager = new ModelManager(
            _root,
            httpClient: http,
            manifest:
            [
                new ModelDefinition(Id,
                [
                    new ModelFile(
                        "model.bin",
                        _server.Url,
                        _content.Length,
                        Convert.ToHexStringLower(SHA256.HashData(_content))),
                ]),
            ]);

        using var cts = new CancellationTokenSource();
        var download = manager.DownloadAsync(Id, ct: cts.Token);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        manager.Dispose();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
    }

    [Fact]
    public void ManifestMatchesTheHashesPinnedByThePlan()
    {
        var expected = new (string Model, string File, long Size, string Sha256)[]
        {
            ("zipformer-en-2023-06-21", "encoder-epoch-99-avg-1.int8.onnx", 187_823_992, "32c98281c7bd8b63e3e142d007251b37f120572e8fdea9a4f5a79ce22b10ec4f"),
            ("zipformer-en-2023-06-21", "decoder-epoch-99-avg-1.int8.onnx", 539_246, "093e23c90869898f761f60aa3363f96d43b9c6e5c06a57860c3a5b3407ab8320"),
            ("zipformer-en-2023-06-21", "joiner-epoch-99-avg-1.int8.onnx", 259_335, "831477d390e59a61f1b6a6f763b9903e6c6366ff6034f1ddba613be82637122f"),
            ("zipformer-en-2023-06-21", "tokens.txt", 5_048, "49e3c2646595fd907228b3c6787069658f67b17377c60aeb8619c4551b2316fb"),
            ("parakeet-tdt-0.6b-v2-int8", "encoder.int8.onnx", 652_282_309, "92a10bd9c23936ea0566c29f963bc57c2a5df4261b6a8921c39abea66557ca8b"),
            ("parakeet-tdt-0.6b-v2-int8", "decoder.int8.onnx", 7_257_753, "4d097bae3bac5c96018d5293ba39f1b657296102b142affda40378f38b020f41"),
            ("parakeet-tdt-0.6b-v2-int8", "joiner.int8.onnx", 1_739_080, "77a29f3e5ac7d37074e0af465391b80f314015d5b97f0f90c6c7767f1d56f428"),
            ("parakeet-tdt-0.6b-v2-int8", "tokens.txt", 9_384, "ec182b70dd42113aff6c5372c75cac58c952443eb22322f57bbd7f53977d497d"),
            ("silero-vad", "silero_vad.onnx", 643_854, "9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6"),
        };

        var actual = ModelManifest.All
            .SelectMany(m => m.Files.Select(f => (m.Id, f.Name, f.Size, f.Sha256)))
            .ToArray();

        Assert.Equal(expected, actual);
        Assert.All(actual, f => Assert.Matches("^[0-9a-f]{64}$", f.Sha256));
        Assert.All(ModelManifest.All.SelectMany(m => m.Files), f =>
        {
            var url = new Uri(f.Url);
            Assert.Equal(Uri.UriSchemeHttps, url.Scheme);
            Assert.EndsWith("/" + f.Name, url.AbsolutePath, StringComparison.Ordinal);
            if (url.Host == "huggingface.co")
            {
                Assert.Matches("/resolve/[0-9a-f]{40}/", url.AbsolutePath);
            }
            else
            {
                Assert.StartsWith("https://github.com/k2-fsa/sherpa-onnx/releases/download/", f.Url, StringComparison.Ordinal);
            }
        });
    }

    private sealed class RecordingProgress : IProgress<ModelDownloadProgress>
    {
        public List<ModelDownloadProgress> Updates { get; } = [];

        public void Report(ModelDownloadProgress value) => Updates.Add(value);
    }

    private sealed class BlockingHttpMessageHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class FileServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly byte[] _content;

        public FileServer(byte[] content)
        {
            _content = content;
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Url = $"http://localhost:{port}/model.bin";
            _listener.Prefixes.Add($"http://localhost:{port}/");
            _listener.Start();
            _ = ServeAsync();
        }

        public string Url { get; }

        public int Requests { get; private set; }

        public long? LastRangeStart { get; private set; }

        public int? CutNextResponseAfter { get; set; }

        public bool IgnoreRange { get; set; }

        public void Dispose() => _listener.Close();

        private async Task ServeAsync()
        {
            while (true)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception error) when (error is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }

                Requests++;
                var range = context.Request.Headers["Range"];
                var start = 0;
                if (range is not null && !IgnoreRange)
                {
                    start = int.Parse(range["bytes=".Length..].TrimEnd('-'), System.Globalization.CultureInfo.InvariantCulture);
                    LastRangeStart = start;
                    context.Response.StatusCode = (int)HttpStatusCode.PartialContent;
                    context.Response.Headers["Content-Range"] = $"bytes {start}-{_content.Length - 1}/{_content.Length}";
                }

                context.Response.ContentLength64 = _content.Length - start;
                try
                {
                    if (CutNextResponseAfter is { } cut)
                    {
                        CutNextResponseAfter = null;
                        await context.Response.OutputStream.WriteAsync(_content.AsMemory(start, cut));
                        await context.Response.OutputStream.FlushAsync();
                        await Task.Delay(200);
                        context.Response.Abort();
                    }
                    else
                    {
                        await context.Response.OutputStream.WriteAsync(_content.AsMemory(start));
                        context.Response.Close();
                    }
                }
                catch (Exception error) when (error is HttpListenerException or IOException)
                {
                    // The client gave up first (size mismatch).
                }
            }
        }
    }
}
