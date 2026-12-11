// Windows: no upstream counterpart (macOS installs speech assets through AssetInventory).

using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Cue.Core.Logging;
using Cue.Core.Platform;

namespace Cue.Speech.Models;

public enum ModelState
{
    NotInstalled,
    Downloading,
    Ready,
    Corrupt,
}

/// <summary><see cref="Percent"/> is 0-100 while downloading, 100 when ready, otherwise 0.</summary>
public readonly record struct ModelStatus(ModelState State, double Percent = 0);

/// <summary>Byte counts cover the whole model, not only <see cref="FileName"/>.</summary>
public sealed record ModelDownloadProgress(string ModelId, string FileName, long BytesReceived, long TotalBytes)
{
    public double Percent => TotalBytes > 0 ? 100.0 * BytesReceived / TotalBytes : 0;
}

/// <summary>A downloaded file did not match the manifest. Its partial files have been deleted.</summary>
public sealed class ModelIntegrityException : IOException
{
    public ModelIntegrityException()
    {
    }

    public ModelIntegrityException(string message)
        : base(message)
    {
    }

    public ModelIntegrityException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Downloads, verifies and locates speech model files under <c>&lt;root&gt;\&lt;model id&gt;\</c>.
/// Downloads land in <c>&lt;id&gt;.partial\</c> (resumable) and the folder is renamed into place only after every file
/// passed its size and SHA-256 check. Models are data files; nothing downloaded is ever executed.
/// </summary>
public sealed class ModelManager : IDisposable
{
    private const string Category = "speech";
    private const int BufferSize = 1 << 16;

    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly CueLogger? _log;
    private readonly Dictionary<string, ModelDefinition> _models;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, double> _active = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _failed = new(StringComparer.Ordinal);

    /// <param name="modelsRoot">Defaults to <see cref="DefaultModelsRoot"/>; point it elsewhere to use provisioned folders.</param>
    public ModelManager(
        string? modelsRoot = null,
        HttpClient? httpClient = null,
        IReadOnlyList<ModelDefinition>? manifest = null,
        CueLogger? log = null)
    {
        ModelsRoot = string.IsNullOrWhiteSpace(modelsRoot) ? DefaultModelsRoot() : Path.GetFullPath(modelsRoot);
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient();
        _log = log;
        _models = (manifest ?? ModelManifest.All).ToDictionary(m => m.Id, StringComparer.Ordinal);
    }

    public string ModelsRoot { get; }

    public static string DefaultModelsRoot() => Path.Combine(CuePaths.LocalAppData(), "Cue", "models");

    public string DirectoryFor(string modelId) => Path.Combine(ModelsRoot, Definition(modelId).Id);

    /// <summary>
    /// Cheap check (presence and size); hashes were verified before the folder was moved into place.
    /// </summary>
    public ModelStatus GetStatus(string modelId)
    {
        var model = Definition(modelId);
        if (_active.TryGetValue(modelId, out var percent))
        {
            return new ModelStatus(ModelState.Downloading, percent);
        }

        var directory = DirectoryFor(modelId);
        if (!Directory.Exists(directory))
        {
            return new ModelStatus(_failed.ContainsKey(modelId) ? ModelState.Corrupt : ModelState.NotInstalled);
        }

        return HasAllFiles(model, directory)
            ? new ModelStatus(ModelState.Ready, 100)
            : new ModelStatus(ModelState.Corrupt);
    }

    /// <summary>Re-hashes an installed (or provisioned) model folder.</summary>
    public async Task<bool> VerifyAsync(string modelId, string? directory = null, CancellationToken ct = default)
    {
        var model = Definition(modelId);
        directory ??= DirectoryFor(modelId);
        if (!HasAllFiles(model, directory))
        {
            return false;
        }

        foreach (var file in model.Files)
        {
            var hash = await HashAsync(Path.Combine(directory, file.Name), ct).ConfigureAwait(false);
            if (!string.Equals(hash, file.Sha256, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Installs a model; a no-op when it is already ready. An interrupted download keeps its partial files and
    /// resumes on the next call; a size or hash mismatch deletes them and throws <see cref="ModelIntegrityException"/>.
    /// </summary>
    public async Task DownloadAsync(
        string modelId,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        var model = Definition(modelId);
        var gate = _gates.GetOrAdd(modelId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (GetStatus(modelId).State == ModelState.Ready)
            {
                return;
            }

            _active[modelId] = 0;
            _failed.TryRemove(modelId, out _);
            await DownloadModelAsync(model, progress, ct).ConfigureAwait(false);
            _log?.Info(Category, $"Model {modelId} installed");
        }
        finally
        {
            _active.TryRemove(modelId, out _);
            gate.Release();
        }
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }

        // SemaphoreSlim without AvailableWaitHandle holds no OS kernel handle; leaving _gates for GC avoids
        // ObjectDisposedException in gate.Release() if a cancelled DownloadAsync is still unwinding.
    }

    private static bool HasAllFiles(ModelDefinition model, string directory) =>
        model.Files.All(f => new FileInfo(Path.Combine(directory, f.Name)) is { Exists: true } info && info.Length == f.Size);

    private ModelDefinition Definition(string modelId) =>
        _models.TryGetValue(modelId, out var model)
            ? model
            : throw new ArgumentException($"Unknown model id '{modelId}'.", nameof(modelId));

    private async Task DownloadModelAsync(
        ModelDefinition model,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken ct)
    {
        var target = DirectoryFor(model.Id);
        var staging = target + ".partial";
        Directory.CreateDirectory(staging);
        var completed = 0L;

        try
        {
            foreach (var file in model.Files)
            {
                ValidateEntry(file);
                var path = Path.Combine(staging, file.Name);
                var before = completed;
                var lastReported = -1.0;

                void Report(long fileBytes)
                {
                    var update = new ModelDownloadProgress(model.Id, file.Name, before + fileBytes, model.TotalBytes);
                    _active[model.Id] = update.Percent;
                    if (update.Percent - lastReported >= 0.5 || fileBytes == file.Size)
                    {
                        lastReported = update.Percent;
                        progress?.Report(update);
                    }
                }

                await FetchAsync(file, path, Report, ct).ConfigureAwait(false);

                // Size first (cheap), then SHA-256.
                var length = new FileInfo(path).Length;
                if (length != file.Size)
                {
                    throw new ModelIntegrityException($"{file.Name}: expected {file.Size} bytes, got {length}.");
                }

                var hash = await HashAsync(path, ct).ConfigureAwait(false);
                if (!string.Equals(hash, file.Sha256, StringComparison.Ordinal))
                {
                    throw new ModelIntegrityException($"{file.Name}: SHA-256 mismatch.");
                }

                completed += file.Size;
                Report(file.Size);
            }
        }
        catch (ModelIntegrityException error)
        {
            _failed[model.Id] = true;
            _log?.Error(Category, $"Model {model.Id} failed verification: {error.Message}");
            Directory.Delete(staging, recursive: true);
            throw;
        }

        if (Directory.Exists(target))
        {
            Directory.Delete(target, recursive: true);
        }

        Directory.Move(staging, target);
    }

    private static void ValidateEntry(ModelFile file)
    {
        if (!string.Equals(Path.GetFileName(file.Name), file.Name, StringComparison.Ordinal) || file.Name.Length == 0)
        {
            throw new InvalidOperationException($"Manifest file name '{file.Name}' is not a plain file name.");
        }

        var uri = new Uri(file.Url);
        // Plain HTTP is accepted for loopback only, so tests can serve files locally.
        if (uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback)
        {
            throw new InvalidOperationException($"Manifest URL for '{file.Name}' must use HTTPS.");
        }
    }

    private async Task FetchAsync(ModelFile file, string path, Action<long> report, CancellationToken ct)
    {
        var have = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (have == file.Size)
        {
            return;
        }

        if (have > file.Size)
        {
            File.Delete(path);
            have = 0;
        }

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallTimeout);

        using var request = new HttpRequestMessage(HttpMethod.Get, file.Url);
        if (have > 0)
        {
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);
        }

        try
        {
            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token)
                .ConfigureAwait(false);

            var resumed = have > 0
                && response.StatusCode == HttpStatusCode.PartialContent
                && response.Content.Headers.ContentRange?.From == have;
            if (!resumed)
            {
                response.EnsureSuccessStatusCode();
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    File.Delete(path);
                    throw new HttpRequestException($"{file.Name}: unexpected response {(int)response.StatusCode}.");
                }

                have = 0; // The server ignored the range: start over.
            }

            var declared = resumed
                ? response.Content.Headers.ContentRange?.Length
                : response.Content.Headers.ContentLength;
            if (declared is { } total && total != file.Size)
            {
                throw new ModelIntegrityException($"{file.Name}: server offers {total} bytes, expected {file.Size}.");
            }

            var source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            await using (source.ConfigureAwait(false))
            {
                var output = new FileStream(path, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None);
                await using (output.ConfigureAwait(false))
                {
                    var buffer = new byte[BufferSize];
                    int read;
                    while ((read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
                    {
                        stall.CancelAfter(StallTimeout);
                        if (have + read > file.Size)
                        {
                            throw new ModelIntegrityException($"{file.Name}: server sent more than {file.Size} bytes.");
                        }

                        await output.WriteAsync(buffer.AsMemory(0, read), stall.Token).ConfigureAwait(false);
                        have += read;
                        report(have);
                    }
                }
            }
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
        {
            throw new IOException($"{file.Name}: download stalled.", error);
        }
    }

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);
        await using (stream.ConfigureAwait(false))
        {
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
        }
    }
}
