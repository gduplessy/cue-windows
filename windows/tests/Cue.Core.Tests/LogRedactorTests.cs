// Windows-only (plan 035). Synthetic token shapes are assembled at run time so repository secret scans stay empty.

using Cue.Core.Logging;

namespace Cue.Core.Tests;

public sealed class LogRedactorTests
{
    [Theory]
    [InlineData("Authorization: bearer ", "abcdefghijklmnopqrstuv", "Authorization: bearer [token]")]
    [InlineData("Authorization: BEARER ", "abcdefghijklmnopqrstuv==", "Authorization: BEARER [token]")]
    [InlineData("Authorization: Bearer   ", "abcdefghijklmnopqrstuv", "Authorization: Bearer   [token]")]
    public void RedactsBearerHeadersCaseInsensitively(string prefix, string secret, string expected) =>
        Assert.Equal(expected, LogRedactor.Redact(prefix + secret));

    [Theory]
    [InlineData("4%2F0", "AfakeAuthorizationCode0123456789")]
    [InlineData("4%2f0", "AfakeAuthorizationCode0123456789")]
    [InlineData("4/0", "AfakeAuthorizationCode0123456789")]
    public void RedactsRawAndUrlEncodedGoogleAuthorizationCodes(string codePrefix, string body)
    {
        var input = $"http://127.0.0.1:43210/?code={codePrefix}{body}&state=abc";

        Assert.Equal("http://127.0.0.1:43210/?code=[token]&state=abc", LogRedactor.Redact(input));
    }

    [Fact]
    public void RedactsAnthropicAndOpenAiApiKeys()
    {
        var anthropic = "sk-" + "ant-fake0123456789abcdef";
        var openAiProj = "sk-" + "proj-fake0123456789abcdefgh";
        var openAiLegacy = "sk-" + "fake0123456789abcdefghij";

        Assert.Equal("ANTHROPIC_API_KEY=[token]", LogRedactor.Redact($"ANTHROPIC_API_KEY={anthropic}"));
        Assert.Equal("OPENAI_API_KEY=[token]", LogRedactor.Redact($"OPENAI_API_KEY={openAiProj}"));
        Assert.Equal("key [token] done", LogRedactor.Redact($"key {openAiLegacy} done"));
    }

    [Theory]
    [InlineData("disk-012345678901234567890123")]
    [InlineData("task-sk-012345678901234567890123")]
    [InlineData("notabearer abcdefghijklmnopqrstuv")]
    public void LeavesNonSecretLookalikesUntouched(string text) =>
        Assert.Equal(text, LogRedactor.Redact(text));
}
