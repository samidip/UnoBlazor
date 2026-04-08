#if __IOS__
using System.Net;
using System.Net.Sockets;
using System.Text;
using Foundation;

namespace UnoBlazor;

internal static class BundleWebContentServerHost
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static BundleWebContentServer? _server;

    public static async Task<Uri> GetBaseUriAsync()
    {
        if (_server is not null)
        {
            return _server.BaseUri;
        }

        await Gate.WaitAsync();
        try
        {
            _server ??= new BundleWebContentServer(ResolveWebRoot());
            return _server.BaseUri;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static string ResolveWebRoot()
    {
        var candidates = new[]
        {
            Path.Combine(NSBundle.MainBundle.BundlePath, "WebContent"),
            Path.Combine(NSBundle.MainBundle.BundlePath, "Webcontent"),
            Path.Combine(NSBundle.MainBundle.ResourcePath, "WebContent"),
            Path.Combine(NSBundle.MainBundle.ResourcePath, "Webcontent")
        };

        foreach (var candidate in candidates)
        {
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "index.html")))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("Unable to locate bundled WebContent for iOS WebView.");
    }
}

internal sealed class BundleWebContentServer : IDisposable
{
    private readonly string _rootPath;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cancellation = new();

    public BundleWebContentServer(string rootPath)
    {
        _rootPath = Path.GetFullPath(rootPath);
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();

        _ = AcceptLoopAsync(_cancellation.Token);
    }

    public Uri BaseUri
    {
        get
        {
            var endpoint = (IPEndPoint)_listener.LocalEndpoint;
            return new Uri($"http://127.0.0.1:{endpoint.Port}/");
        }
    }

    public void Dispose()
    {
        _cancellation.Cancel();
        _listener.Stop();
        _cancellation.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client, cancellationToken), cancellationToken);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using var _ = client;
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, false, 8192, leaveOpen: true);

        try
        {
            var requestLine = await reader.ReadLineAsync();
            if (string.IsNullOrWhiteSpace(requestLine))
            {
                return;
            }

            while (!string.IsNullOrEmpty(await reader.ReadLineAsync()))
            {
            }

            var requestParts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (requestParts.Length < 2)
            {
                await WriteResponseAsync(stream, 400, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Bad Request"), cancellationToken);
                return;
            }

            var method = requestParts[0];
            if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
            {
                await WriteResponseAsync(stream, 405, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Method Not Allowed"), cancellationToken);
                return;
            }

            var localPath = ResolveLocalPath(requestParts[1]);
            if (localPath is null)
            {
                await WriteResponseAsync(stream, 404, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not Found"), cancellationToken);
                return;
            }

            var bytes = await File.ReadAllBytesAsync(localPath, cancellationToken);
            var contentType = GetContentType(localPath);
            var includeBody = !string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);
            await WriteResponseAsync(stream, 200, contentType, bytes, cancellationToken, includeBody);
        }
        catch
        {
            if (stream.CanWrite)
            {
                var body = Encoding.UTF8.GetBytes("Internal Server Error");
                await WriteResponseAsync(stream, 500, "text/plain; charset=utf-8", body, cancellationToken);
            }
        }
    }

    private string? ResolveLocalPath(string rawTarget)
    {
        var target = rawTarget.Split('?', '#')[0];
        var relativePath = Uri.UnescapeDataString(target.TrimStart('/'));
        if (string.IsNullOrEmpty(relativePath))
        {
            relativePath = "index.html";
        }

        relativePath = relativePath.Replace('/', Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(_rootPath, relativePath));
        if (!fullPath.StartsWith(_rootPath, StringComparison.Ordinal))
        {
            return null;
        }

        if (Directory.Exists(fullPath))
        {
            fullPath = Path.Combine(fullPath, "index.html");
        }

        return File.Exists(fullPath) ? fullPath : null;
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int statusCode,
        string contentType,
        byte[] body,
        CancellationToken cancellationToken,
        bool includeBody = true)
    {
        var reasonPhrase = statusCode switch
        {
            200 => "OK",
            400 => "Bad Request",
            404 => "Not Found",
            405 => "Method Not Allowed",
            _ => "Internal Server Error"
        };

        var headerText = new StringBuilder()
            .Append($"HTTP/1.1 {statusCode} {reasonPhrase}\r\n")
            .Append($"Content-Type: {contentType}\r\n")
            .Append($"Content-Length: {body.Length}\r\n")
            .Append("Cache-Control: no-store\r\n")
            .Append("Connection: close\r\n")
            .Append("\r\n")
            .ToString();

        var headerBytes = Encoding.ASCII.GetBytes(headerText);
        await stream.WriteAsync(headerBytes, cancellationToken);
        if (includeBody)
        {
            await stream.WriteAsync(body, cancellationToken);
        }

        await stream.FlushAsync(cancellationToken);
    }

    private static string GetContentType(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".html" => "text/html; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".json" => "application/json; charset=utf-8",
            ".wasm" => "application/wasm",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".svg" => "image/svg+xml",
            ".ico" => "image/x-icon",
            ".dat" => "application/octet-stream",
            ".txt" => "text/plain; charset=utf-8",
            _ => "application/octet-stream"
        };
    }
}
#endif