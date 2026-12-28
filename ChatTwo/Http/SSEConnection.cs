using System.Collections.Concurrent;
using System.Text;
using ChatTwo.Http.MessageProtocol;
using WatsonWebserver.Core;

namespace ChatTwo.Http;

public class SSEConnection
{
    private volatile bool Stopping;

    // An SSE comment line: browsers ignore it, but it keeps an idle stream from looking dead to the front end's
    // watchdog (which reconnects after 45 s of silence) and makes a vanished client fail the send here.
    private static readonly byte[] KeepAlive = Encoding.UTF8.GetBytes(": keep-alive\n\n");
    private const long KeepAliveMs = 15_000;
    private readonly CancellationToken Token;

    public bool Done;
    public readonly ConcurrentQueue<BaseEvent> OutboundQueue = new();

    public SSEConnection(CancellationToken token)
    {
        Token = token;
    }

    public async Task HandleEventLoop(HttpContextBase ctx)
    {
        try
        {
            ctx.Response.Headers.Add("Content-Type", "text/event-stream");
            ctx.Response.Headers.Add("Cache-Control", "no-cache");
            ctx.Response.Headers.Add("Connection", "keep-alive");

            ctx.Response.ChunkedTransfer = true;
            var lastSent = Environment.TickCount64;
            while (!Token.IsCancellationRequested && !Stopping)
            {
                await Task.Delay(10, Token);
                if (Token.IsCancellationRequested)
                    return;

                byte[] payload;
                if (OutboundQueue.TryDequeue(out var outgoingEvent))
                    payload = outgoingEvent.Build();
                else if (Environment.TickCount64 - lastSent >= KeepAliveMs)
                    payload = KeepAlive;
                else
                    continue;

                lastSent = Environment.TickCount64;
                if (!await ctx.Response.SendChunk(payload, false, Token))
                {
                    Plugin.Log.Debug("SSE connection was unable to send new data");
                    Plugin.Log.Debug($"Client disconnected: {ctx.Guid}");
                    return;
                }
            }
        }
        catch (TaskCanceledException)
        {
            // Ignore
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "SSE handler failed.");
        }
        finally
        {
            // "No Content" (204) didn't work for Firefox, so manually closing the connection on client side
            await ctx.Response.SendChunk(new CloseEvent().Build(), true, Token);

            // Manually confirm that we have finished our connection, even if the final response failed
            // This can happen if the client disconnects before the server does
            ctx.Response.ResponseSent = true;

            Done = true;
        }
    }

    /// <summary>Ends the event loop without waiting for it; the client sees a close event and reconnects.</summary>
    public void Stop() => Stopping = true;

    public async ValueTask DisposeAsync()
    {
        Stopping = true;

        var timeout = 1000; // 1000ms
        while (timeout > 0)
        {
            if (Done)
                break;

            timeout -= 100;
            await Task.Delay(100);
            Plugin.Log.Debug("Sleeping because EventServer still alive");
        }
    }
}