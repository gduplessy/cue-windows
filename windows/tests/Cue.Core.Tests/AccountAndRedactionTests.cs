// Windows-only (plan 023). Token-shaped strings are assembled at run time so that a secret scan of the repository
// stays empty.

using Cue.Core.Accounts;
using Cue.Core.Logging;
using Cue.Core.Models;

namespace Cue.Core.Tests;

public sealed class AccountAndRedactionTests
{
    private static readonly string AccessToken = "ya" + "29.a0Fake_access-token";
    private static readonly string ClientValue = "GOC" + "SPX-fake_client_value";
    private static readonly string FeedUrl = "https://calendar.example/ical/private-0123456789/basic.ics";

    [Fact]
    public void TokensFeedAddressesAndEmailsAreReplaced()
    {
        var refresh = "1//0fake_refresh-token_0123456789";
        var code = "4/0AfakeAuthorizationCode0123456789";
        var jwt = "eyJhbGciOiJub25lIn0.eyJlbWFpbCI6InhAeSJ9.sig";
        var text = $"a {AccessToken} b {refresh} c {code} d {ClientValue} e {jwt} f Bearer abcdefghijklmnopqrstuv "
            + $"g {FeedUrl} h robin.vale+x@fabrikam.example i";

        Assert.Equal(
            "a [token] b [token] c [token] d [token] e [token] f Bearer [token] g [calendar-feed] h [email] i",
            LogRedactor.Redact(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Joined https://meet.google.com/abc-defg-hij at 3/4 of the way")]
    [InlineData("see https://example.com/1//2 and @team")]
    public void OrdinaryTextIsUntouched(string text) => Assert.Equal(text, LogRedactor.Redact(text));

    [Fact]
    public void NothingSensitiveReachesTheLogsOrTraces()
    {
        var root = Directory.CreateTempSubdirectory("cue-redact-").FullName;
        try
        {
            var logger = new CueLogger(root);
            logger.SetLLMTraceEnabled(true);
            logger.StartSessionTrace("Sync with priya@contoso.example", "claude");
            logger.Info("account", $"token {AccessToken}");
            logger.Warn("account", $"feed {FeedUrl}");
            logger.Error("account", "attendee priya@contoso.example");
            logger.RecordLLMExchange(
                role: "brief",
                backend: "claude",
                model: "fake",
                systemPrompt: $"secret {ClientValue}",
                prompt: "Attendees: Priya <priya@contoso.example>",
                response: $"saw {AccessToken}",
                durationMs: 1,
                toolCalls: [new LLMToolTraceEntry("WebSearch", "priya@contoso.example", FeedUrl, 1, false)],
                metadata: new Dictionary<string, string> { ["who"] = "priya@contoso.example" });
            logger.EndSessionTrace();
            logger.Flush();

            var written = string.Concat(Directory.GetFiles(root, "*", SearchOption.AllDirectories).Select(ReadShared));
            Assert.Contains("[email]", written, StringComparison.Ordinal);
            Assert.Contains("[token]", written, StringComparison.Ordinal);
            Assert.DoesNotContain("priya@", written, StringComparison.Ordinal);
            Assert.DoesNotContain(AccessToken, written, StringComparison.Ordinal);
            Assert.DoesNotContain(ClientValue, written, StringComparison.Ordinal);
            Assert.DoesNotContain("private-0123456789", written, StringComparison.Ordinal);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Theory]
    [InlineData(null, "Priya")]
    [InlineData("You", "Priya")]
    [InlineData("", "Priya")]
    [InlineData("Pri", "Pri")]
    public void TheDisplayNameComesFromTheAccountOnlyWhenNotCustomized(string? current, string expected)
    {
        var settings = AppSettings.Default;
        if (current is not null)
        {
            settings = settings with { UserDisplayName = current };
        }
        var account = new AccountInfo("Priya Nair", "priya@contoso.example", AccountState.SignedIn);

        Assert.Equal(expected, AccountIdentity.WithDisplayNameFrom(settings, account).UserDisplayName);
    }

    [Fact]
    public void ASignedOutAccountChangesNothingAndNeverPrintsItsOwner()
    {
        var settings = AppSettings.Default with { UserDisplayName = "You" };
        Assert.Equal("You", AccountIdentity.WithDisplayNameFrom(settings, AccountInfo.SignedOut).UserDisplayName);

        var account = new AccountInfo("Priya Nair", "priya@contoso.example", AccountState.SignedIn);
        Assert.DoesNotContain("priya", account.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
