using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using Cue.Core.Accounts;
using Cue.Platform.Windows.Google;
using Google.Apis.Auth.OAuth2.Responses;

namespace Cue.Platform.Tests.Google;

public sealed class DpapiDataStoreTests : IDisposable
{
    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task RoundTripsAndDeletes()
    {
        var store = new DpapiDataStore(_folder.Path);
        await store.StoreAsync("user", new TokenResponse { RefreshToken = FakeGoogle.RefreshToken });

        var read = await new DpapiDataStore(_folder.Path).GetAsync<TokenResponse>("user");
        Assert.Equal(FakeGoogle.RefreshToken, read.RefreshToken);

        await store.DeleteAsync<TokenResponse>("user");
        Assert.Null(store.Get<TokenResponse>("user"));
    }

    [Fact]
    public async Task TheFileIsNotPlaintext()
    {
        var store = new DpapiDataStore(_folder.Path);
        await store.StoreAsync("user", new TokenResponse { RefreshToken = FakeGoogle.RefreshToken });

        Assert.Single(Directory.GetFiles(_folder.Path));
        var onDisk = _folder.AllBytesAsText();
        Assert.DoesNotContain(FakeGoogle.RefreshToken, onDisk, StringComparison.Ordinal);
        Assert.DoesNotContain("refresh_token", onDisk, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADamagedFileReadsAsNothingAndClearRemovesEverything()
    {
        var store = new DpapiDataStore(_folder.Path);
        await store.StoreAsync("user", "value");
        File.WriteAllBytes(Directory.GetFiles(_folder.Path).Single(), [1, 2, 3]);
        Assert.Null(store.Get<string>("user"));

        await store.ClearAsync();
        Assert.Empty(Directory.GetFiles(_folder.Path));
    }
}

public sealed class LoopbackCodeReceiverTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(20);

    private static async Task<(LoopbackReply Reply, string Page)> Redirect(string query)
    {
        using var receiver = LoopbackCodeReceiver.Start();
        var waiting = receiver.WaitAsync("expected", Soon);
        using var client = new HttpClient();
        var page = await client.GetStringAsync(new Uri(receiver.RedirectUri + "?" + query));
        return (await waiting, page);
    }

    [Fact]
    public async Task ReturnsTheCode()
    {
        var (reply, page) = await Redirect("code=4%2Fabc&state=expected");
        Assert.Equal((SignInStatus.Success, "4/abc"), (reply.Status, reply.Code));
        Assert.DoesNotContain("4/abc", page, StringComparison.Ordinal);
        Assert.DoesNotContain("4/abc", reply.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("error=access_denied&state=expected", SignInStatus.AccessDenied)]
    [InlineData("error=server_error&state=expected", SignInStatus.Failed)]
    [InlineData("code=abc&state=other", SignInStatus.StateMismatch)]
    [InlineData("code=abc", SignInStatus.StateMismatch)]
    public async Task MapsTheOtherReplies(string query, SignInStatus expected)
    {
        var (reply, _) = await Redirect(query);
        Assert.Equal(expected, reply.Status);
        Assert.Null(reply.Code);
    }

    [Fact]
    public async Task IgnoresStrayRequestsAndAnswersOnlyOnce()
    {
        using var receiver = LoopbackCodeReceiver.Start();
        Assert.StartsWith("http://127.0.0.1:", receiver.RedirectUri, StringComparison.Ordinal);
        var waiting = receiver.WaitAsync("expected", Soon);
        using var client = new HttpClient();

        // A spare connection that never speaks must not hold up the real one.
        using var idle = new TcpClient();
        await idle.ConnectAsync(IPAddress.Loopback, new Uri(receiver.RedirectUri).Port);
        using var favicon = await client.GetAsync(new Uri(receiver.RedirectUri + "favicon.ico"));
        Assert.Equal(HttpStatusCode.NotFound, favicon.StatusCode);
        Assert.False(waiting.IsCompleted);

        await client.GetStringAsync(new Uri(receiver.RedirectUri + "?code=abc&state=expected"));
        Assert.Equal(SignInStatus.Success, (await waiting).Status);
        using var late = new HttpClient();
        await Assert.ThrowsAsync<HttpRequestException>(() => late.GetAsync(new Uri(receiver.RedirectUri + "?code=x&state=expected")));
    }

    [Fact]
    public async Task TimesOutAndCancels()
    {
        using var first = LoopbackCodeReceiver.Start();
        Assert.Equal(SignInStatus.TimedOut, (await first.WaitAsync("s", TimeSpan.FromMilliseconds(100))).Status);

        using var second = LoopbackCodeReceiver.Start();
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        Assert.Equal(SignInStatus.Cancelled, (await second.WaitAsync("s", Soon, cancel.Token)).Status);
    }

    [Fact]
    public void APortInUseThrows()
    {
        using var first = LoopbackCodeReceiver.Start();
        Assert.Throws<SocketException>(() => LoopbackCodeReceiver.Start(new Uri(first.RedirectUri).Port));
    }
}

public sealed class GoogleAccountProviderTests : IDisposable
{
    private readonly FakeGoogle _google = new();

    public void Dispose() => _google.Dispose();

    [Fact]
    public async Task SignsInWithPkceAndKeepsTheTokensEncrypted()
    {
        using var account = _google.Account();
        var changes = 0;
        account.StateChanged += () => changes++;

        var result = await account.SignInAsync();

        Assert.True(result.Succeeded, result.Detail);
        Assert.Equal(new AccountInfo("Robin Vale", FakeGoogle.Email, AccountState.SignedIn), account.CurrentAccount);
        Assert.False(account.HasCalendarAccess);
        Assert.Equal(1, changes);

        var query = FakeGoogle.Query(_google.ConsentPages.Single());
        Assert.Equal("openid email profile", query["scope"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.NotEmpty(query["code_challenge"]);
        Assert.Equal(64, query["state"].Length);
        Assert.StartsWith("http://127.0.0.1:", query["redirect_uri"], StringComparison.Ordinal);
        var exchange = _google.Handler.Requests.Single();
        Assert.Contains("code_verifier=", exchange.Body, StringComparison.Ordinal);
        Assert.Contains("code=fake-code", exchange.Body, StringComparison.Ordinal);

        var onDisk = _google.Folder.AllBytesAsText();
        Assert.DoesNotContain(FakeGoogle.RefreshToken, onDisk, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeGoogle.AccessToken, onDisk, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeGoogle.Email, onDisk, StringComparison.Ordinal);

        using var restarted = _google.Account();
        Assert.Equal(account.CurrentAccount, restarted.CurrentAccount);
    }

    [Theory]
    [InlineData("Deny", SignInStatus.AccessDenied)]
    [InlineData("WrongState", SignInStatus.StateMismatch)]
    [InlineData("Nothing", SignInStatus.TimedOut)]
    public async Task ARefusedAttemptStaysSignedOut(string reply, SignInStatus expected)
    {
        _google.Reply = Enum.Parse<BrowserReply>(reply);
        using var account = _google.Account(timeout: TimeSpan.FromSeconds(_google.Reply == BrowserReply.Nothing ? 0.2 : 20));

        Assert.Equal(expected, (await account.SignInAsync()).Status);
        Assert.Equal(AccountState.SignedOut, account.CurrentAccount.State);
        Assert.Empty(_google.Handler.Requests);
    }

    [Fact]
    public async Task APortInUseAndAMissingClientAreTypedResults()
    {
        using var occupied = LoopbackCodeReceiver.Start();
        using var account = _google.Account(port: new Uri(occupied.RedirectUri).Port);
        Assert.Equal(SignInStatus.ListenerFailed, (await account.SignInAsync()).Status);

        using var unconfigured = _google.Account(config: GoogleOAuthConfig.None);
        Assert.False(unconfigured.IsConfigured);
        Assert.Equal(SignInStatus.NotConfigured, (await unconfigured.SignInAsync()).Status);
        Assert.Empty(_google.ConsentPages);
    }

    [Fact]
    public async Task AWaitingSignInCanBeCancelled()
    {
        _google.Reply = BrowserReply.Nothing;
        using var account = _google.Account();
        var signIn = account.SignInAsync();
        Assert.Equal(SignInStatus.Failed, (await account.SignInAsync()).Status);

        account.CancelSignIn();
        Assert.Equal(SignInStatus.Cancelled, (await signIn).Status);
    }

    [Fact]
    public async Task AsksForCalendarScopesOnlyWhenNeeded()
    {
        using var account = _google.Account();
        await account.SignInAsync();

        Assert.True((await account.EnsureCalendarScopeAsync()).Succeeded);
        Assert.True(account.HasCalendarAccess);
        Assert.False(account.CanListCalendars);
        var query = FakeGoogle.Query(_google.ConsentPages[^1]);
        Assert.Equal($"openid email profile {GoogleAccountProvider.EventsScope}", query["scope"]);
        Assert.Equal(FakeGoogle.Email, query["login_hint"]);

        Assert.True((await account.EnsureCalendarScopeAsync()).Succeeded);
        Assert.Equal(2, _google.ConsentPages.Count);

        Assert.True((await account.EnsureCalendarListScopeAsync()).Succeeded);
        Assert.True(account.CanListCalendars);
        Assert.DoesNotContain("gmail", _google.ConsentPages[^1].Query, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("drive", _google.ConsentPages[^1].Query, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AnUntickedCalendarPermissionIsReported()
    {
        _google.Ticks = scope => scope != GoogleAccountProvider.EventsScope;
        using var account = _google.Account();
        await account.SignInAsync();

        Assert.Equal(SignInStatus.CalendarNotGranted, (await account.EnsureCalendarScopeAsync()).Status);
        Assert.Equal(AccountState.SignedIn, account.CurrentAccount.State);
        Assert.False(account.HasCalendarAccess);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task SignOutRevokesTheRefreshTokenAndDeletesTheStore(HttpStatusCode status, bool revoked)
    {
        _google.RevokeStatus = status;
        using var account = _google.Account();
        await account.SignInAsync();

        Assert.Equal(revoked, await account.SignOutAsync());

        var revoke = _google.Handler.Requests.Single(r => r.Uri.AbsoluteUri.StartsWith(GoogleAccountProvider.RevokeUrl, StringComparison.Ordinal));
        Assert.Equal(HttpMethod.Post, revoke.Method);
        Assert.Empty(revoke.Uri.Query);
        Assert.Equal("token=" + Uri.EscapeDataString(FakeGoogle.RefreshToken), revoke.Body);
        Assert.Equal(AccountState.SignedOut, account.CurrentAccount.State);
        Assert.Empty(Directory.GetFiles(_google.Folder.Path));
    }

    [Fact]
    public async Task AnExpiredTokenIsRefreshedAndKeepsTheRefreshToken()
    {
        _google.ExpiresIn = 1;
        using var account = _google.Account();
        await account.SignInAsync();

        Assert.Equal(FakeGoogle.AccessToken + "-refreshed", await account.GetAccessTokenAsync());
        Assert.Equal(FakeGoogle.RefreshToken, _google.Store().Get<TokenResponse>("user")!.RefreshToken);
    }

    [Fact]
    public async Task InvalidGrantAsksForAReconnectUntilTheUserSignsInAgain()
    {
        _google.ExpiresIn = 1;
        using var account = _google.Account();
        await account.SignInAsync();
        await account.EnsureCalendarScopeAsync();
        _google.RefreshIsRevoked = true;

        Assert.Null(await account.GetAccessTokenAsync());
        Assert.Equal(AccountState.NeedsReconnect, account.CurrentAccount.State);
        Assert.False(account.HasCalendarAccess);
        using var restarted = _google.Account();
        Assert.Equal(AccountState.NeedsReconnect, restarted.CurrentAccount.State);

        _google.RefreshIsRevoked = false;
        Assert.True((await account.SignInAsync()).Succeeded);
        Assert.True(account.HasCalendarAccess);
    }

    [Fact]
    public void ConfigurationComesFromTheFirstCompleteFileAndNeverPrintsItsValues()
    {
        var empty = Path.Combine(_google.Folder.Path, "empty.json");
        var real = Path.Combine(_google.Folder.Path, "real.json");
        var broken = Path.Combine(_google.Folder.Path, "broken.json");
        File.WriteAllText(empty, """{ "clientId": "", "clientSecret": "" }""");
        File.WriteAllText(broken, "{ not json");
        File.WriteAllText(real, """{ "ClientId": "id.apps.example", "ClientSecret": "value-123" }""");

        var config = GoogleOAuthConfig.Load([Path.Combine(_google.Folder.Path, "missing.json"), broken, empty, real]);

        Assert.Equal(("id.apps.example", "value-123"), (config.ClientId, config.ClientSecret));
        Assert.DoesNotContain("value-123", config.ToString(), StringComparison.Ordinal);
        Assert.False(GoogleOAuthConfig.Load([empty]).IsConfigured);
    }

    [Fact]
    public void TheShippedPlaceholderHoldsNoClient()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Cue.sln")))
        {
            directory = directory.Parent;
        }
        var shipped = Path.Combine(directory!.FullName, "src", "Cue.App", GoogleOAuthConfig.ShippedFileName);
        Assert.True(File.Exists(shipped));
        Assert.False(GoogleOAuthConfig.Load([shipped]).IsConfigured);
    }

    [Theory]
    [InlineData("https://evil.example", FakeGoogle.DefaultClientId, 3600)]
    [InlineData("https://accounts.google.com", "wrong-client.apps.example", 3600)]
    [InlineData("https://accounts.google.com", FakeGoogle.DefaultClientId, -600)]
    public async Task RejectsIdTokenWithInvalidIssuerAudienceOrExpiration(string iss, string aud, int expOffsetSeconds)
    {
        _google.IdTokenIssuer = iss;
        _google.IdTokenAudience = aud;
        _google.IdTokenExpiration = DateTimeOffset.UtcNow.AddSeconds(expOffsetSeconds).ToUnixTimeSeconds();
        using var account = _google.Account();

        var result = await account.SignInAsync();

        Assert.Equal(SignInStatus.Failed, result.Status);
        Assert.Equal(AccountState.SignedOut, account.CurrentAccount.State);
    }

    [Theory]
    [InlineData("https://accounts.google.com", 3600)]
    [InlineData("accounts.google.com", 3600)]
    [InlineData("https://accounts.google.com", -120)]
    public void ReadIdentityAcceptsValidIssuerAudienceAndClockSkew(string iss, int expOffsetSeconds)
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var token = FakeGoogle.BuildIdToken(iss, FakeGoogle.DefaultClientId, now.AddSeconds(expOffsetSeconds).ToUnixTimeSeconds());

        var identity = GoogleAccountProvider.ReadIdentity(token, FakeGoogle.DefaultClientId, now);

        Assert.Equal(("Robin Vale", FakeGoogle.Email), identity);
    }

    [Theory]
    [InlineData("not-a-jwt")]
    [InlineData("a.!!!invalid-base64!!!.c")]
    [InlineData("a.bm90LWpzb24.c")]
    public void ReadIdentityReturnsNullForMalformedTokens(string rawToken)
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

        Assert.Null(GoogleAccountProvider.ReadIdentity(rawToken, FakeGoogle.DefaultClientId, now));
    }
}
