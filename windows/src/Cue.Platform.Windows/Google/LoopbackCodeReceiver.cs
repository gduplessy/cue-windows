// Windows-only (plan 023). The single-use loopback redirect of OAuth 2.0 for installed apps. Used instead of
// Google.Apis' LocalServerCodeReceiver, which neither checks `state` nor lets the port or timeout be chosen.

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Cue.Core.Accounts;

namespace Cue.Platform.Windows.Google;

public sealed record LoopbackReply(SignInStatus Status, string? Code = null, string? Detail = null)
{
    // The record default would print the authorization code.
    public override string ToString() => $"LoopbackReply({Status})";
}

/// <summary>Listens on <c>127.0.0.1</c> only, answers one redirect, then closes.</summary>
public sealed class LoopbackCodeReceiver : IDisposable
{
    private const int MaxRequestBytes = 16 * 1024;
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(10);

    private readonly TcpListener _listener;
    private bool _disposed;

    private LoopbackCodeReceiver(TcpListener listener)
    {
        _listener = listener;
        RedirectUri = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
    }

    public string RedirectUri { get; }

    /// <param name="port">0 lets Windows pick a free port.</param>
    /// <exception cref="SocketException">The port cannot be opened.</exception>
    public static LoopbackCodeReceiver Start(int port = 0)
    {
        var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        try
        {
            listener.Start();
        }
        catch (SocketException)
        {
            listener.Dispose();
            throw;
        }
        return new LoopbackCodeReceiver(listener);
    }

    public static string NewState() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    public async Task<LoopbackReply> WaitAsync(string expectedState, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(expectedState);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var reply = new TaskCompletionSource<LoopbackReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var accepting = AcceptAsync(expectedState, reply, stop.Token);
        try
        {
            return await reply.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return new LoopbackReply(SignInStatus.TimedOut);
        }
        catch (OperationCanceledException)
        {
            return new LoopbackReply(SignInStatus.Cancelled);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            Dispose();
            await accepting.ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _listener.Dispose();
    }

    // Connections are served side by side: a browser may open a spare one that never sends anything.
    private async Task AcceptAsync(string state, TaskCompletionSource<LoopbackReply> reply, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(stop).ConfigureAwait(false);
                _ = ServeAsync(client, state, reply, stop);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException
            or InvalidOperationException)
        {
        }
    }

    private static async Task ServeAsync(
        TcpClient client, string state, TaskCompletionSource<LoopbackReply> reply, CancellationToken stop)
    {
        using var connection = client;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(ConnectionTimeout);
        try
        {
            var stream = connection.GetStream();
            var target = await ReadTargetAsync(stream, limit.Token).ConfigureAwait(false);
            var result = target is null ? null : Interpret(target, state);
            if (result is null || reply.Task.IsCompleted)
            {
                await RespondAsync(stream, "404 Not Found", "Nothing here.", limit.Token).ConfigureAwait(false);
                return;
            }
            var message = result.Status == SignInStatus.Success
                ? "Cue received the reply from Google. You can close this tab."
                : "Sign-in did not complete. You can close this tab and try again from Cue.";
            // Answer first: completing the reply closes the listener.
            await RespondAsync(stream, "200 OK", message, limit.Token).ConfigureAwait(false);
            reply.TrySetResult(result);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or SocketException
            or ObjectDisposedException)
        {
        }
    }

    /// <summary>The request target of a GET, once the headers are complete.</summary>
    private static async Task<string?> ReadTargetAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxRequestBytes];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            length += read;
            if (buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) >= 0)
            {
                var text = Encoding.ASCII.GetString(buffer, 0, length);
                var parts = text[..text.IndexOf("\r\n", StringComparison.Ordinal)].Split(' ');
                return parts.Length == 3 && parts[0] == "GET" ? parts[1] : null;
            }
        }
        return null;
    }

    /// <summary>Null for requests that are not the redirect (favicon and the like).</summary>
    private static LoopbackReply? Interpret(string target, string expectedState)
    {
        var question = target.IndexOf('?', StringComparison.Ordinal);
        if (question < 0 || target[..question] != "/")
        {
            return null;
        }
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in target[(question + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0)
            {
                query[Uri.UnescapeDataString(pair[..equals])] = Uri.UnescapeDataString(pair[(equals + 1)..]);
            }
        }
        var code = query.GetValueOrDefault("code");
        var error = query.GetValueOrDefault("error");
        if (code is null && error is null)
        {
            return null;
        }
        if (query.GetValueOrDefault("state") != expectedState)
        {
            return new LoopbackReply(SignInStatus.StateMismatch);
        }
        if (error is not null)
        {
            return error == "access_denied"
                ? new LoopbackReply(SignInStatus.AccessDenied)
                : new LoopbackReply(SignInStatus.Failed, Detail: error);
        }
        return string.IsNullOrEmpty(code)
            ? new LoopbackReply(SignInStatus.Failed, Detail: "empty code")
            : new LoopbackReply(SignInStatus.Success, code);
    }

    private static async Task RespondAsync(NetworkStream stream, string status, string message, CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes(
            $"<!doctype html><meta charset=\"utf-8\"><title>Cue</title><body style=\"font:16px system-ui;margin:3rem\">{message}</body>");
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\n"
            + "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        stream.Socket.Shutdown(SocketShutdown.Send);
    }
}
