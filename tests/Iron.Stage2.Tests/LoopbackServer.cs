using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Iron.Stage2.Tests;

/// <summary>A raw HTTP/1.1 server on 127.0.0.1 for transport tests (redirects, oversized bodies). Answers each request with <c>respond(path)</c>.</summary>
internal sealed class LoopbackServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private int _hits;

    public LoopbackServer(Func<string, byte[]> respond)
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(() => LoopAsync(respond, _stop.Token));
    }

    public int Port { get; }
    public int Hits => Volatile.Read(ref _hits);

    public static byte[] Response(int code, string reason, string body, params string[] headers)
    {
        var b = Encoding.UTF8.GetBytes(body);
        var h = $"HTTP/1.1 {code} {reason}\r\nContent-Length: {b.Length}\r\nConnection: close\r\n" + string.Concat(headers.Select(x => x + "\r\n")) + "\r\n";
        return [.. Encoding.ASCII.GetBytes(h), .. b];
    }

    private async Task LoopAsync(Func<string, byte[]> respond, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct);
            }
            catch (Exception)
            {
                return;
            }

            using (client)
            {
                Interlocked.Increment(ref _hits);
                var stream = client.GetStream();
                var head = new StringBuilder();
                var buf = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(buf.AsMemory(0, 1), ct) == 1)
                {
                    head.Append((char)buf[0]);
                }

                var path = head.ToString().Split(' ') is { Length: > 1 } parts ? parts[1] : "/";
                try
                {
                    await stream.WriteAsync(respond(path), ct);
                }
                catch (IOException)
                {
                    // the client closed early (it refused the body): fine
                }
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _stop.Dispose();
    }
}
