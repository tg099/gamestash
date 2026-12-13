namespace Gamestash.Proxy;

/// <summary>
/// Forwards a request to the real server without caching: uploads, version files, hosts that aren't on
/// the list, servers without range support. Redirects are passed to the client as they are.
/// </summary>
public sealed class Passthrough(IHttpClientFactory http, ILogger<Passthrough> log)
{
    public const string ClientName = "upstream-pass";

    private static readonly HashSet<string> Hop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authorization", "TE", "Trailer",
        "Transfer-Encoding", "Upgrade", CacheProxy.LoopHeader,
    };

    public async Task ForwardAsync(HttpContext ctx, string host, string pathAndQuery, Action<long> count, int port = 80)
    {
        var req = ctx.Request;
        var authority = port is > 0 and not 80 ? $"{host}:{port}" : host;
        if (!Uri.TryCreate($"http://{authority}{pathAndQuery}", UriKind.Absolute, out var target))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        using var msg = new HttpRequestMessage(new HttpMethod(req.Method), target);
        var hasBody = req.ContentLength > 0 || req.Headers.TransferEncoding.Count > 0;
        if (hasBody) msg.Content = new StreamContent(req.Body);
        else if (req.ContentLength == 0) msg.Content = new ByteArrayContent([]);
        foreach (var (name, values) in req.Headers)
        {
            if (Hop.Contains(name)) continue;
            if (!msg.Headers.TryAddWithoutValidation(name, values.ToArray()) && msg.Content is not null)
                msg.Content.Headers.TryAddWithoutValidation(name, values.ToArray());
        }
        msg.Headers.TryAddWithoutValidation(CacheProxy.LoopHeader, CacheProxy.Name);

        HttpResponseMessage res;
        try
        {
            res = await http.CreateClient(ClientName).SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            return; // the PC went away
        }
        catch (Exception e) when (e is HttpRequestException or UpstreamException or IOException or OperationCanceledException)
        {
            // OperationCanceledException here: the client's timeout, not the PC
            log.LogInformation("Passthrough to {Host} failed: {Message}", host, e.Message);
            ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }

        using (res)
        {
            var out_ = ctx.Response;
            out_.StatusCode = (int)res.StatusCode;
            foreach (var (name, values) in res.Headers)
                if (!Hop.Contains(name)) out_.Headers[name] = values.ToArray();
            foreach (var (name, values) in res.Content.Headers)
                if (!Hop.Contains(name)) out_.Headers[name] = values.ToArray();
            out_.Headers[CacheProxy.LoopHeader] = CacheProxy.Name;
            if (HttpMethods.IsHead(req.Method)) return;

            await using var body = await res.Content.ReadAsStreamAsync(ctx.RequestAborted);
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1 << 16);
            try
            {
                int n;
                while ((n = await body.ReadAsync(buffer, ctx.RequestAborted)) > 0)
                {
                    await out_.Body.WriteAsync(buffer.AsMemory(0, n), ctx.RequestAborted);
                    count(n);
                }
            }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
            {
                // the PC went away mid-body
            }
            catch (Exception e) when ((e is IOException or HttpRequestException or OperationCanceledException) && !ctx.RequestAborted.IsCancellationRequested)
            {
                ctx.Abort();
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }
}
