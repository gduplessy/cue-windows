// A fictional Google: the token, revoke and Calendar endpoints, and a browser that follows the consent redirect.
// No test talks to the network beyond 127.0.0.1.

using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using Cue.Platform.Windows.Google;
using Google.Apis.Http;
using Google.Apis.Json;

namespace Cue.Platform.Tests.Google;

internal sealed class TempFolder : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("CueAuth-").FullName;

    public string AllBytesAsText() => string.Concat(
        Directory.GetFiles(Path, "*", SearchOption.AllDirectories).Select(f => Encoding.Latin1.GetString(File.ReadAllBytes(f))));

    public void Dispose() => Directory.Delete(Path, recursive: true);
}

internal sealed record Request(HttpMethod Method, Uri Uri, string Body, string? Authorization);

internal sealed class FakeHandler(Func<Request, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<Request> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var seen = new Request(request.Method, request.RequestUri!, body, request.Headers.Authorization?.ToString());
        lock (Requests)
        {
            Requests.Add(seen);
        }
        return respond(seen);
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

internal sealed class FakeFactory(HttpMessageHandler handler) : HttpClientFactory
{
    protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => handler;
}

internal enum BrowserReply
{
    Allow,
    Deny,
    WrongState,
    Nothing,
}

internal sealed class FakeGoogle : IDisposable
{
    public const string DefaultClientId = "fake-client.apps.example";
    public const string Email = "robin@fabrikam.example";
    // Assembled so that a scan of the repository for real Google tokens stays empty.
    public const string AccessToken = "ya" + "29.fake-access-token";
    public const string RefreshToken = "1//fake-refresh-token-0123456789";

    public FakeGoogle() => Handler = new FakeHandler(Respond);

    public TempFolder Folder { get; } = new();

    public FakeHandler Handler { get; }

    public List<Uri> ConsentPages { get; } = [];

    public BrowserReply Reply { get; set; } = BrowserReply.Allow;

    /// <summary>Scopes the user leaves ticked; null grants all that were asked for.</summary>
    public Func<string, bool>? Ticks { get; set; }

    public bool RefreshIsRevoked { get; set; }

    public HttpStatusCode RevokeStatus { get; set; } = HttpStatusCode.OK;

    public int ExpiresIn { get; set; } = 3600;

    public string IdTokenIssuer { get; set; } = "https://accounts.google.com";

    public string IdTokenAudience { get; set; } = DefaultClientId;

    public long? IdTokenExpiration { get; set; }

    public string? RawIdToken { get; set; }

    public Func<Request, HttpResponseMessage>? Calendar { get; set; }

    private string _grantedScope = "";

    public DpapiDataStore Store() => new(Folder.Path);

    public GoogleAccountProvider Account(TimeSpan? timeout = null, int port = 0, GoogleOAuthConfig? config = null) => new(
        config ?? new GoogleOAuthConfig(DefaultClientId, "fake-client-value"),
        Store(),
        new GoogleAccountOptions
        {
            OpenBrowser = Browse,
            HttpClientFactory = new FakeFactory(Handler),
            SignInTimeout = timeout ?? TimeSpan.FromSeconds(20),
            LoopbackPort = port,
        });

    public static Dictionary<string, string> Query(Uri uri) => uri.Query.TrimStart('?')
        .Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(pair => pair.Split('=', 2))
        .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => p.Length > 1 ? Uri.UnescapeDataString(p[1].Replace('+', ' ')) : "");

    public void Dispose()
    {
        Handler.Dispose();
        Folder.Dispose();
    }

    private void Browse(Uri page)
    {
        ConsentPages.Add(page);
        var query = Query(page);
        _grantedScope = string.Join(' ', query["scope"].Split(' ').Where(s => Ticks?.Invoke(s) ?? true));
        if (Reply == BrowserReply.Nothing)
        {
            return;
        }
        var state = Reply == BrowserReply.WrongState ? "forged" : query["state"];
        var answer = Reply == BrowserReply.Deny ? "error=access_denied" : "code=fake-code";
        _ = Task.Run(async () =>
        {
            using var browser = new HttpClient();
            await browser.GetAsync(new Uri($"{query["redirect_uri"]}?{answer}&state={state}"));
        });
    }

    private HttpResponseMessage Respond(Request request)
    {
        if (request.Uri.AbsoluteUri == GoogleAccountProvider.RevokeUrl)
        {
            return new HttpResponseMessage(RevokeStatus);
        }
        if (request.Uri.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
        {
            var refresh = request.Body.Contains("grant_type=refresh_token", StringComparison.Ordinal);
            if (refresh && RefreshIsRevoked)
            {
                return FakeHandler.Json("""{"error":"invalid_grant"}""", HttpStatusCode.BadRequest);
            }
            return FakeHandler.Json(NewtonsoftJsonSerializer.Instance.Serialize(new Dictionary<string, object?>
            {
                ["access_token"] = refresh ? AccessToken + "-refreshed" : AccessToken,
                ["expires_in"] = ExpiresIn,
                ["token_type"] = "Bearer",
                ["refresh_token"] = refresh ? null : RefreshToken,
                ["scope"] = refresh ? null : _grantedScope,
                ["id_token"] = refresh ? null : IdToken(),
            }));
        }
        return Calendar?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    // Unsigned and fictional: the provider reads the claims of the token it fetched itself.
    private string IdToken()
    {
        if (RawIdToken is not null)
        {
            return RawIdToken;
        }
        var exp = IdTokenExpiration ?? DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        return BuildIdToken(IdTokenIssuer, IdTokenAudience, exp, Email, "Robin Vale");
    }

    public static string BuildIdToken(string iss, string aud, long exp, string email = Email, string name = "Robin Vale")
    {
        static string Part(string json) =>
            Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var payload = NewtonsoftJsonSerializer.Instance.Serialize(new Dictionary<string, object?>
        {
            ["iss"] = iss,
            ["aud"] = aud,
            ["exp"] = exp,
            ["email"] = email,
            ["name"] = name,
        });
        return $"{Part("""{"alg":"none"}""")}.{Part(payload)}.unsigned";
    }
}
