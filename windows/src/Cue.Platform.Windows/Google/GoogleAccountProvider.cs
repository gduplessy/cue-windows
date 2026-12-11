// Windows-only (plan 023, design doc section 3.1). Sign in with Google: authorization code + PKCE in the system
// browser with a loopback redirect. There is no Cue backend; tokens stay on this PC, DPAPI-encrypted.
//
// Every request names the whole scope set (what is granted plus what is new), so it does not depend on Google
// extending an earlier grant for an installed app.

using System.ComponentModel;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Cue.Core.Accounts;
using Cue.Core.Logging;
using Google;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Calendar.v3;
using Google.Apis.Http;
using Google.Apis.Services;

namespace Cue.Platform.Windows.Google;

public sealed class GoogleAccountOptions
{
    /// <summary>Shows the consent page in the system browser.</summary>
    public required Action<Uri> OpenBrowser { get; init; }

    /// <summary>Null uses the library's default; tests supply a fake.</summary>
    public IHttpClientFactory? HttpClientFactory { get; init; }

    public TimeSpan SignInTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>0 picks a free port.</summary>
    public int LoopbackPort { get; init; }
}

public sealed class GoogleAccountProvider : ICalendarAccount, IDisposable
{
    public const string EventsScope = "https://www.googleapis.com/auth/calendar.events.readonly";
    public const string CalendarListScope = "https://www.googleapis.com/auth/calendar.calendarlist.readonly";
    public const string RevokeUrl = "https://oauth2.googleapis.com/revoke";

    private const string UserKey = "user";
    private const string ProfileKey = "google-profile";

    private static readonly string[] IdentityScopes = ["openid", "email", "profile"];
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    private readonly GoogleOAuthConfig _config;
    private readonly DpapiDataStore _store;
    private readonly GoogleAccountOptions _options;
    private readonly CueLogger? _log;
    private readonly IHttpClientFactory _http;

    // Guards the stored tokens: a refresh must not write them back after a sign-out deleted them.
    private readonly SemaphoreSlim _tokens = new(1, 1);
    private readonly SemaphoreSlim _interactive = new(1, 1);
    private readonly Lock _state = new();
    private CancellationTokenSource? _signIn;
    private Profile? _profile;

    public GoogleAccountProvider(GoogleOAuthConfig config, DpapiDataStore store, GoogleAccountOptions options, CueLogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        _config = config;
        _store = store;
        _options = options;
        _log = log;
        _http = options.HttpClientFactory ?? new HttpClientFactory();
        _profile = store.Get<Profile>(ProfileKey);
    }

    public event Action? StateChanged;

    public bool IsConfigured => _config.IsConfigured;

    public AccountInfo CurrentAccount
    {
        get
        {
            lock (_state)
            {
                return _profile is { } p
                    ? new AccountInfo(p.Name, p.Email, p.NeedsReconnect ? AccountState.NeedsReconnect : AccountState.SignedIn)
                    : AccountInfo.SignedOut;
            }
        }
    }

    public bool HasCalendarAccess => Granted(EventsScope);

    public bool CanListCalendars => HasCalendarAccess && Granted(CalendarListScope);

    public IReadOnlyList<string> SelectedCalendarIds
    {
        get
        {
            lock (_state)
            {
                return _profile?.CalendarIds is { Count: > 0 } ids ? [.. ids] : [ICalendarAccount.PrimaryCalendarId];
            }
        }
    }

    public void SetSelectedCalendarIds(IReadOnlyList<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        lock (_state)
        {
            if (_profile is null)
            {
                return;
            }
            _profile = _profile with { CalendarIds = [.. ids.Distinct(StringComparer.Ordinal)] };
            _store.Store(ProfileKey, _profile);
        }
        StateChanged?.Invoke();
    }

    public Task<SignInResult> SignInAsync(CancellationToken cancellationToken = default) =>
        AuthorizeAsync([], cancellationToken);

    public Task<SignInResult> EnsureCalendarScopeAsync(CancellationToken cancellationToken = default) =>
        HasCalendarAccess
            ? Task.FromResult(new SignInResult(SignInStatus.Success))
            : AuthorizeAsync([EventsScope], cancellationToken);

    public Task<SignInResult> EnsureCalendarListScopeAsync(CancellationToken cancellationToken = default) =>
        CanListCalendars
            ? Task.FromResult(new SignInResult(SignInStatus.Success))
            : AuthorizeAsync([EventsScope, CalendarListScope], cancellationToken);

    public async Task<bool> SignOutAsync(CancellationToken cancellationToken = default)
    {
        CancelSignIn();
        var revoked = true;
        await _tokens.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var token = _store.Get<TokenResponse>(UserKey);
            if ((token?.RefreshToken ?? token?.AccessToken) is { Length: > 0 } secret)
            {
                revoked = await RevokeAsync(secret, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            // Local deletion happens even when revoking failed or was cancelled.
            try
            {
                _store.Delete<TokenResponse>(UserKey);
                lock (_state)
                {
                    _profile = null;
                    _store.Delete<Profile>(ProfileKey);
                }
            }
            finally
            {
                _tokens.Release();
                StateChanged?.Invoke();
            }
        }
        _log?.Info("account", revoked ? "Signed out of Google" : "Signed out of Google; the revoke request failed");
        return revoked;
    }

    /// <summary>
    /// A usable access token, or null when there is none to be had (signed out, or the grant is gone).
    /// Network and server failures are thrown.
    /// </summary>
    public async Task<string?> GetAccessTokenAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        await _tokens.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (CurrentAccount.State != AccountState.SignedIn)
            {
                return null;
            }
            var token = _store.Get<TokenResponse>(UserKey);
            if (token is null)
            {
                MarkNeedsReconnect();
                return null;
            }
            if (!forceRefresh && !string.IsNullOrEmpty(token.AccessToken) && !token.IsStale)
            {
                return token.AccessToken;
            }
            if (string.IsNullOrEmpty(token.RefreshToken) || !_config.IsConfigured)
            {
                MarkNeedsReconnect();
                return null;
            }
            try
            {
                using var flow = CreateFlow(IdentityScopes);
                var fresh = await flow.RefreshTokenAsync(UserKey, token.RefreshToken, cancellationToken).ConfigureAwait(false);
                // A refresh reply omits what does not change.
                fresh.RefreshToken ??= token.RefreshToken;
                fresh.Scope ??= token.Scope;
                fresh.IdToken = null;
                _store.Store(UserKey, fresh);
                return fresh.AccessToken;
            }
            catch (TokenResponseException error) when (error.Error?.Error == "invalid_grant")
            {
                MarkNeedsReconnect();
                return null;
            }
        }
        finally
        {
            _tokens.Release();
        }
    }

    /// <summary>The grant no longer works; the user has to sign in again.</summary>
    public void MarkNeedsReconnect()
    {
        lock (_state)
        {
            if (_profile is null or { NeedsReconnect: true })
            {
                return;
            }
            _profile = _profile with { NeedsReconnect = true };
            _store.Store(ProfileKey, _profile);
        }
        _log?.Warn("account", "Google access was revoked or expired; reconnect in Settings");
        StateChanged?.Invoke();
    }

    public async Task<IReadOnlyList<CalendarChoice>?> ListCalendarsAsync(CancellationToken cancellationToken = default)
    {
        if (!CanListCalendars)
        {
            return null;
        }
        try
        {
            var token = await GetAccessTokenAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            if (token is null)
            {
                return null;
            }
            using var service = CreateCalendarService(token);
            var choices = new List<CalendarChoice>();
            string? page = null;
            do
            {
                var request = service.CalendarList.List();
                request.PageToken = page;
                var list = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
                foreach (var entry in list.Items ?? [])
                {
                    var primary = entry.Primary == true;
                    var id = primary ? ICalendarAccount.PrimaryCalendarId : entry.Id;
                    if (!string.IsNullOrEmpty(id))
                    {
                        choices.Add(new CalendarChoice(id, entry.SummaryOverride ?? entry.Summary ?? id, primary));
                    }
                }
                page = list.NextPageToken;
            }
            while (!string.IsNullOrEmpty(page) && choices.Count < 500);
            return [.. choices.OrderByDescending(c => c.IsPrimary).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)];
        }
        catch (Exception error) when (error is GoogleApiException or HttpRequestException or TokenResponseException
            || (error is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _log?.Warn("account", $"Could not list calendars ({error.GetType().Name})");
            return null;
        }
    }

    internal CalendarService CreateCalendarService(string accessToken) => new(new BaseClientService.Initializer
    {
        // A fixed token: refreshing happens only in GetAccessTokenAsync, under the token gate.
        HttpClientInitializer = GoogleCredential.FromAccessToken(accessToken),
        HttpClientFactory = _http,
        ApplicationName = "Cue",
    });

    public void CancelSignIn()
    {
        lock (_state)
        {
            _signIn?.Cancel();
        }
    }

    public void Dispose() => CancelSignIn();

    private bool Granted(string scope)
    {
        lock (_state)
        {
            return _profile is { NeedsReconnect: false } p && p.Scopes.Contains(scope, StringComparer.Ordinal);
        }
    }

    private async Task<SignInResult> AuthorizeAsync(IReadOnlyList<string> extraScopes, CancellationToken cancellationToken)
    {
        if (!_config.IsConfigured)
        {
            return new SignInResult(SignInStatus.NotConfigured);
        }
        if (!await _interactive.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
        {
            return new SignInResult(SignInStatus.Failed, "A sign-in is already waiting in your browser.");
        }
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            lock (_state)
            {
                _signIn = attempt;
            }
            return await RunAuthorizationAsync(extraScopes, attempt.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested)
        {
            return new SignInResult(SignInStatus.Cancelled);
        }
        catch (Exception error) when (error is TokenResponseException or HttpRequestException or IOException
            or UnauthorizedAccessException or OperationCanceledException or JsonException or FormatException
            or InvalidOperationException or Win32Exception or CryptographicException)
        {
            // Only a code or a type name: messages can quote what was sent.
            var detail = error is TokenResponseException token ? token.Error?.Error : error.GetType().Name;
            _log?.Warn("account", $"Google sign-in failed: {detail}");
            return new SignInResult(SignInStatus.Failed, detail);
        }
        finally
        {
            lock (_state)
            {
                _signIn = null;
            }
            _interactive.Release();
        }
    }

    private async Task<SignInResult> RunAuthorizationAsync(IReadOnlyList<string> extraScopes, CancellationToken cancellationToken)
    {
        Profile? previous;
        lock (_state)
        {
            previous = _profile;
        }
        string[] calendarScopes = [EventsScope, CalendarListScope];
        var scopes = IdentityScopes
            .Concat(calendarScopes.Where(s => previous?.Scopes.Contains(s, StringComparer.Ordinal) == true))
            .Concat(extraScopes)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        LoopbackCodeReceiver receiver;
        try
        {
            receiver = LoopbackCodeReceiver.Start(_options.LoopbackPort);
        }
        catch (SocketException error)
        {
            _log?.Warn("account", $"Could not open the sign-in port ({error.SocketErrorCode})");
            return new SignInResult(SignInStatus.ListenerFailed, error.SocketErrorCode.ToString());
        }

        using (receiver)
        using (var flow = CreateFlow(scopes, previous?.Email))
        {
            var request = flow.CreateAuthorizationCodeRequest(receiver.RedirectUri, out var verifier);
            var state = LoopbackCodeReceiver.NewState();
            request.State = state;
            var page = request.Build();

            var waiting = receiver.WaitAsync(state, _options.SignInTimeout, cancellationToken);
            _options.OpenBrowser(page);
            var reply = await waiting.ConfigureAwait(false);
            if (reply.Status != SignInStatus.Success)
            {
                _log?.Info("account", $"Google sign-in ended: {reply.Status}");
                return new SignInResult(reply.Status, reply.Detail);
            }

            await _tokens.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var kept = _store.Get<TokenResponse>(UserKey);
                var token = await flow
                    .ExchangeCodeForTokenAsync(UserKey, reply.Code, verifier, receiver.RedirectUri, cancellationToken)
                    .ConfigureAwait(false);
                if (ReadIdentity(token.IdToken, _config.ClientId, DateTimeOffset.UtcNow, _log) is not { } identity)
                {
                    return new SignInResult(SignInStatus.Failed, "Google did not return an account.");
                }

                var sameAccount = string.Equals(previous?.Email, identity.Email, StringComparison.OrdinalIgnoreCase);
                if (string.IsNullOrEmpty(token.RefreshToken) && sameAccount)
                {
                    token.RefreshToken = kept?.RefreshToken;
                }
                token.IdToken = null;
                _store.Store(UserKey, token);

                // The user can untick permissions on the consent page; the reply names what was granted.
                var profile = new Profile
                {
                    Name = identity.Name,
                    Email = identity.Email,
                    Scopes = [.. (token.Scope ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)],
                    CalendarIds = sameAccount ? previous!.CalendarIds : [],
                };
                lock (_state)
                {
                    _profile = profile;
                    _store.Store(ProfileKey, profile);
                }
            }
            finally
            {
                _tokens.Release();
            }
        }

        _log?.Info("account", "Signed in with Google");
        StateChanged?.Invoke();
        return extraScopes.All(Granted)
            ? new SignInResult(SignInStatus.Success)
            : new SignInResult(SignInStatus.CalendarNotGranted);
    }

    private PkceGoogleAuthorizationCodeFlow CreateFlow(IReadOnlyList<string> scopes, string? loginHint = null) =>
        new(new GoogleAuthorizationCodeFlow.Initializer
        {
            ClientSecrets = new ClientSecrets { ClientId = _config.ClientId, ClientSecret = _config.ClientSecret },
            Scopes = scopes,
            // This class stores the tokens itself, so the library never writes them behind the token gate.
            DataStore = new DiscardingDataStore(),
            HttpClientFactory = _http,
            LoginHint = loginHint,
            // Without it, adding a scope can skip the page that yields a refresh token.
            Prompt = "consent",
        });

    // The ID token comes straight from Google's token endpoint over TLS, so its signature needs no second check
    // (OpenID Connect Core 3.1.3.7). Validate iss, aud and exp per 3.1.3.7. It is read once and not stored.
    internal static (string Name, string Email)? ReadIdentity(
        string? idToken, string expectedClientId, DateTimeOffset now, CueLogger? log = null)
    {
        if (idToken?.Split('.') is not [_, var payload, _] || string.IsNullOrEmpty(expectedClientId))
        {
            return null;
        }
        try
        {
            var base64 = payload.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + ((4 - (base64.Length % 4)) % 4), '=');
            using var document = JsonDocument.Parse(Convert.FromBase64String(base64));
            var claims = document.RootElement;
            if (claims.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var iss = claims.TryGetProperty("iss", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
            if (iss is not ("https://accounts.google.com" or "accounts.google.com"))
            {
                log?.Warn("account", "Google ID token had an unexpected issuer");
                return null;
            }

            var aud = claims.TryGetProperty("aud", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            if (!string.Equals(aud, expectedClientId, StringComparison.Ordinal))
            {
                log?.Warn("account", "Google ID token audience did not match the configured client");
                return null;
            }

            if (!claims.TryGetProperty("exp", out var expElement)
                || expElement.ValueKind != JsonValueKind.Number
                || !expElement.TryGetInt64(out var expSeconds))
            {
                log?.Warn("account", "Google ID token was missing a valid expiration");
                return null;
            }

            DateTimeOffset expiresAt;
            try
            {
                expiresAt = DateTimeOffset.FromUnixTimeSeconds(expSeconds);
            }
            catch (ArgumentOutOfRangeException)
            {
                log?.Warn("account", "Google ID token expiration was out of range");
                return null;
            }
            if (expiresAt <= now - ClockSkew)
            {
                log?.Warn("account", "Google ID token was expired");
                return null;
            }

            var email = claims.TryGetProperty("email", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            if (string.IsNullOrWhiteSpace(email))
            {
                return null;
            }
            var name = claims.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            return (name?.Trim() ?? "", email.Trim());
        }
        catch (Exception error) when (error is FormatException or JsonException)
        {
            log?.Warn("account", $"Google ID token could not be parsed ({error.GetType().Name})");
            return null;
        }
    }

    private async Task<bool> RevokeAsync(string secret, CancellationToken cancellationToken)
    {
        try
        {
            using var client = _http.CreateHttpClient(new CreateHttpClientArgs { ApplicationName = "Cue" });
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(RequestTimeout);
            // In the body: a token never goes into an address.
            using var form = new FormUrlEncodedContent([new KeyValuePair<string, string>("token", secret)]);
            using var response = await client.PostAsync(new Uri(RevokeUrl), form, limit.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            return false;
        }
    }

    private sealed class DiscardingDataStore : global::Google.Apis.Util.Store.IDataStore
    {
        public Task StoreAsync<T>(string key, T value) => Task.CompletedTask;

        public Task DeleteAsync<T>(string key) => Task.CompletedTask;

        public Task<T> GetAsync<T>(string key) => Task.FromResult<T>(default!);

        public Task ClearAsync() => Task.CompletedTask;
    }

    private sealed record Profile
    {
        public string Name { get; init; } = "";

        public string Email { get; init; } = "";

        public List<string> Scopes { get; init; } = [];

        public List<string> CalendarIds { get; init; } = [];

        public bool NeedsReconnect { get; init; }
    }
}
