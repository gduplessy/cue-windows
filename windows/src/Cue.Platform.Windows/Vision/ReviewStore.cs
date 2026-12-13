using System.Security.Cryptography;
using System.Text.Json;
using Cue.Core.Vision;

namespace Cue.Platform.Windows.Vision;

public sealed class ReviewStore(string directory)
{
    private const int MaxBytes = 16 * 1024 * 1024;
    private static readonly byte[] Entropy = "Cue.Vision.v1"u8.ToArray();
    private string FileFor(Guid id) => Path.Combine(directory, $"{id:N}.review");

    public void Save(SavedReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        _ = review.Restore();
        Directory.CreateDirectory(directory);
        var plain = JsonSerializer.SerializeToUtf8Bytes(review);
        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        if (encrypted.Length > MaxBytes) throw new InvalidDataException();
        string path = FileFor(review.Id);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, encrypted);
            File.Move(temp, path);
        }
        finally { File.Delete(temp); }
    }

    public void Delete(Guid id) => File.Delete(FileFor(id));

    public IEnumerable<Guid> List()
    {
        if (!Directory.Exists(directory)) yield break;
        foreach (var file in Directory.EnumerateFiles(directory, "*.review"))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id)) yield return id;
    }

    public SavedReview? Load(Guid id)
    {
        try
        {
            using var stream = File.OpenRead(FileFor(id));
            if (stream.Length is <= 0 or > MaxBytes) return null;
            var encrypted = new byte[stream.Length];
            stream.ReadExactly(encrypted);
            var plain = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            try
            {
                var review = JsonSerializer.Deserialize<SavedReview>(plain);
                if (review is null || review.Id != id) return null;
                _ = review.Restore();
                return review;
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (Exception e) when (e is CryptographicException or IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
