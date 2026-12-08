// Windows-only (plan 023). Replaces Google.Apis' plaintext FileDataStore: every value is encrypted with DPAPI for
// the current Windows user.

using System.Security.Cryptography;
using System.Text;
using Cue.Core.Platform;
using Google.Apis.Json;
using Google.Apis.Util.Store;

namespace Cue.Platform.Windows.Google;

public sealed class DpapiDataStore : IDataStore
{
    private const string Extension = ".bin";

    // Not a secret: it only keeps other DPAPI users of this account from decrypting these files by accident.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Cue.Auth.v1");

    private readonly Lock _gate = new();

    public DpapiDataStore(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        Folder = folder;
    }

    public static string DefaultFolder => Path.Combine(CuePaths.LocalAppData(), "Cue", "auth");

    public string Folder { get; }

    public Task StoreAsync<T>(string key, T value)
    {
        Store(key, value);
        return Task.CompletedTask;
    }

    public Task DeleteAsync<T>(string key)
    {
        Delete<T>(key);
        return Task.CompletedTask;
    }

    public Task<T> GetAsync<T>(string key) => Task.FromResult(Get<T>(key)!);

    public Task ClearAsync()
    {
        lock (_gate)
        {
            if (Directory.Exists(Folder))
            {
                foreach (var file in Directory.GetFiles(Folder, "*" + Extension))
                {
                    File.Delete(file);
                }
            }
        }
        return Task.CompletedTask;
    }

    public void Store<T>(string key, T value)
    {
        var plain = Encoding.UTF8.GetBytes(NewtonsoftJsonSerializer.Instance.Serialize(value));
        var sealedBytes = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
        CryptographicOperations.ZeroMemory(plain);
        var path = PathFor<T>(key);
        lock (_gate)
        {
            Directory.CreateDirectory(Folder);
            var temporary = path + ".tmp";
            File.WriteAllBytes(temporary, sealedBytes);
            File.Move(temporary, path, overwrite: true);
        }
    }

    /// <summary>Missing, damaged and foreign files all read as "nothing stored".</summary>
    public T? Get<T>(string key)
    {
        var path = PathFor<T>(key);
        try
        {
            byte[] sealedBytes;
            lock (_gate)
            {
                if (!File.Exists(path))
                {
                    return default;
                }
                sealedBytes = File.ReadAllBytes(path);
            }
            var plain = ProtectedData.Unprotect(sealedBytes, Entropy, DataProtectionScope.CurrentUser);
            var value = NewtonsoftJsonSerializer.Instance.Deserialize<T>(Encoding.UTF8.GetString(plain));
            CryptographicOperations.ZeroMemory(plain);
            return value;
        }
        catch (Exception error) when (error is CryptographicException or IOException or UnauthorizedAccessException
            or Newtonsoft.Json.JsonException)
        {
            return default;
        }
    }

    public void Delete<T>(string key)
    {
        var path = PathFor<T>(key);
        lock (_gate)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private string PathFor<T>(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var name = SHA256.HashData(Encoding.UTF8.GetBytes($"{typeof(T).FullName}-{key}"));
        return Path.Combine(Folder, Convert.ToHexStringLower(name, 0, 16) + Extension);
    }
}
