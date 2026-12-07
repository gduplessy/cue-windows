// Windows: no upstream counterpart. macOS gets its speech assets from the OS (AssetInventory).
// Sizes and SHA-256 values are the ones pinned in plans/020-speech-engine-sherpa-onnx.md (spike 005).

using System.Text.Json;

namespace Cue.Speech.Models;

/// <summary>One downloadable model data file.</summary>
public sealed record ModelFile(string Name, string Url, long Size, string Sha256);

/// <summary>A model: the files that live together in <c>&lt;models root&gt;\&lt;id&gt;\</c>.</summary>
public sealed record ModelDefinition(string Id, IReadOnlyList<ModelFile> Files)
{
    public long TotalBytes => Files.Sum(f => f.Size);
}

public static class ModelManifest
{
    public const string ZipformerId = "zipformer-en-2023-06-21";
    public const string ParakeetId = "parakeet-tdt-0.6b-v2-int8";
    public const string SileroVadId = "silero-vad";

    public const string ZipformerEncoder = "encoder-epoch-99-avg-1.int8.onnx";
    public const string ZipformerDecoder = "decoder-epoch-99-avg-1.int8.onnx";
    public const string ZipformerJoiner = "joiner-epoch-99-avg-1.int8.onnx";
    public const string ParakeetEncoder = "encoder.int8.onnx";
    public const string ParakeetDecoder = "decoder.int8.onnx";
    public const string ParakeetJoiner = "joiner.int8.onnx";
    public const string TokensFile = "tokens.txt";
    public const string SileroVadFile = "silero_vad.onnx";

    // Hugging Face URLs are pinned to a commit revision, never "main".
    private const string Json = """
        [
          {
            "id": "zipformer-en-2023-06-21",
            "files": [
              {
                "name": "encoder-epoch-99-avg-1.int8.onnx",
                "url": "https://huggingface.co/csukuangfj/sherpa-onnx-streaming-zipformer-en-2023-06-21/resolve/9a65b6ea94c311ca770c2bf895b30f456a22d703/encoder-epoch-99-avg-1.int8.onnx",
                "size": 187823992,
                "sha256": "32c98281c7bd8b63e3e142d007251b37f120572e8fdea9a4f5a79ce22b10ec4f"
              },
              {
                "name": "decoder-epoch-99-avg-1.int8.onnx",
                "url": "https://huggingface.co/csukuangfj/sherpa-onnx-streaming-zipformer-en-2023-06-21/resolve/9a65b6ea94c311ca770c2bf895b30f456a22d703/decoder-epoch-99-avg-1.int8.onnx",
                "size": 539246,
                "sha256": "093e23c90869898f761f60aa3363f96d43b9c6e5c06a57860c3a5b3407ab8320"
              },
              {
                "name": "joiner-epoch-99-avg-1.int8.onnx",
                "url": "https://huggingface.co/csukuangfj/sherpa-onnx-streaming-zipformer-en-2023-06-21/resolve/9a65b6ea94c311ca770c2bf895b30f456a22d703/joiner-epoch-99-avg-1.int8.onnx",
                "size": 259335,
                "sha256": "831477d390e59a61f1b6a6f763b9903e6c6366ff6034f1ddba613be82637122f"
              },
              {
                "name": "tokens.txt",
                "url": "https://huggingface.co/csukuangfj/sherpa-onnx-streaming-zipformer-en-2023-06-21/resolve/9a65b6ea94c311ca770c2bf895b30f456a22d703/tokens.txt",
                "size": 5048,
                "sha256": "49e3c2646595fd907228b3c6787069658f67b17377c60aeb8619c4551b2316fb"
              }
            ]
          },
          {
            "id": "parakeet-tdt-0.6b-v2-int8",
            "files": [
              {
                "name": "encoder.int8.onnx",
                "url": "https://huggingface.co/csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8/resolve/84b478d541cdbf0c296a7ab5f1e20a6f8f998114/encoder.int8.onnx",
                "size": 652282309,
                "sha256": "92a10bd9c23936ea0566c29f963bc57c2a5df4261b6a8921c39abea66557ca8b"
              },
              {
                "name": "decoder.int8.onnx",
                "url": "https://huggingface.co/csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8/resolve/84b478d541cdbf0c296a7ab5f1e20a6f8f998114/decoder.int8.onnx",
                "size": 7257753,
                "sha256": "4d097bae3bac5c96018d5293ba39f1b657296102b142affda40378f38b020f41"
              },
              {
                "name": "joiner.int8.onnx",
                "url": "https://huggingface.co/csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8/resolve/84b478d541cdbf0c296a7ab5f1e20a6f8f998114/joiner.int8.onnx",
                "size": 1739080,
                "sha256": "77a29f3e5ac7d37074e0af465391b80f314015d5b97f0f90c6c7767f1d56f428"
              },
              {
                "name": "tokens.txt",
                "url": "https://huggingface.co/csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8/resolve/84b478d541cdbf0c296a7ab5f1e20a6f8f998114/tokens.txt",
                "size": 9384,
                "sha256": "ec182b70dd42113aff6c5372c75cac58c952443eb22322f57bbd7f53977d497d"
              }
            ]
          },
          {
            "id": "silero-vad",
            "files": [
              {
                "name": "silero_vad.onnx",
                "url": "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx",
                "size": 643854,
                "sha256": "9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6"
              }
            ]
          }
        ]
        """;

    public static IReadOnlyList<ModelDefinition> All { get; } =
        JsonSerializer.Deserialize<List<ModelDefinition>>(Json, JsonSerializerOptions.Web)!;
}
