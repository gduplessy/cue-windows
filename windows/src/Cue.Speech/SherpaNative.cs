// Windows: the C# wrapper 2.0.3 exposes hotwords only per recognizer. The C API also accepts them per stream,
// which is what makes vocabulary updates live without reloading the model.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using SherpaOnnx;

namespace Cue.Speech;

internal static class SherpaNative
{
    /// <summary>False when sherpa-onnx rejected the configuration (the wrapper does not check).</summary>
    public static bool IsValid(OnlineRecognizer recognizer) => Handle(recognizer).Handle != IntPtr.Zero;

    public static bool IsValid(OfflineRecognizer recognizer) => Handle(recognizer).Handle != IntPtr.Zero;

    public static bool IsValid(VoiceActivityDetector detector) => Handle(detector).Handle != IntPtr.Zero;

    /// <summary>
    /// A stream biased towards <paramref name="hotwords"/> (token-piece lines separated by <c>/</c>).
    /// Requires a <c>modified_beam_search</c> recognizer. Null when the native call fails.
    /// </summary>
    public static OnlineStream? CreateStreamWithHotwords(OnlineRecognizer recognizer, string hotwords)
    {
        var utf8 = new byte[Encoding.UTF8.GetByteCount(hotwords) + 1];
        Encoding.UTF8.GetBytes(hotwords, utf8);
        var stream = SherpaOnnxCreateOnlineStreamWithHotwords(Handle(recognizer).Handle, utf8);
        GC.KeepAlive(recognizer);
        return stream == IntPtr.Zero ? null : new OnlineStream(stream);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_handle")]
    private static extern ref HandleRef Handle(OnlineRecognizer recognizer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_handle")]
    private static extern ref HandleRef Handle(OfflineRecognizer recognizer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_handle")]
    private static extern ref HandleRef Handle(VoiceActivityDetector detector);

    [DllImport("sherpa-onnx-c-api", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories | DllImportSearchPath.AssemblyDirectory)]
    private static extern IntPtr SherpaOnnxCreateOnlineStreamWithHotwords(IntPtr recognizer, byte[] hotwords);
}
