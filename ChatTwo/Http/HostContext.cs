using ChatTwo.Resources;
using ChatTwo.Util;
using WatsonWebserver.Core;
using WatsonWebserver.Lite;

namespace ChatTwo.Http;

public class HostContext
{
    public readonly ServerCore Core;

    public bool IsActive;
    public bool IsStopping;

    // Initialized at webserver start
    public WebserverLite Host = null!;
    public Processing Processing = null!;
    public RouteController RouteController = null!;

    // Added and removed on webserver threads, enumerated on the framework thread: copy, change, swap the reference.
    private readonly Lock ConnectionsLock = new();
    private SSEConnection[] Connections = [];
    public SSEConnection[] EventConnections => Volatile.Read(ref Connections);

    public void AddConnection(SSEConnection sse)
    {
        lock (ConnectionsLock)
            Volatile.Write(ref Connections, [..Connections, sse]);
    }

    public void RemoveConnection(SSEConnection sse)
    {
        lock (ConnectionsLock)
            Volatile.Write(ref Connections, Connections.Where(c => c != sse).ToArray());
    }

    public readonly CancellationTokenSource TokenSource = new();
    public readonly string StaticDir = Path.Combine(Plugin.Interface.AssemblyLocation.DirectoryName!, "Frontend/");

    public HostContext(ServerCore core)
    {
        Core = core;
    }

    public bool Start()
    {
        try
        {
            Host = new WebserverLite(new WebserverSettings("*", Plugin.Config.WebinterfacePort), DefaultRoute);

            Processing = new Processing(this);
            RouteController = new RouteController(this);

            Host.Routes.PreAuthentication.Content.BaseDirectory = StaticDir;
            Host.Routes.AuthenticateRequest = CheckAuthenticationCookie;
            Host.Events.ExceptionEncountered += ExceptionEncountered;

            // Settings
            #if DEBUG
            Host.Settings.Debug.Requests = true;
            Host.Settings.Debug.Routing = true;
            Host.Settings.Debug.Responses = true;
            Host.Settings.Debug.AccessControl = true;
            #endif
            Host.Events.Logger = logMessage => Plugin.Log.Debug(logMessage);

            IsActive = true;
            return true;
        }
        catch (Exception ex)
        {
            IsActive = false;
            Plugin.Log.Error(ex, "Initialization of the webserver failed.");
            return false;
        }
    }

    // False when the server is not listening (e.g. the port is taken). Start()'s objects are then
    // released and IsActive cleared, so a later Start() begins clean instead of leaking them.
    public bool Run()
    {
        try
        {
            Host.Start(TokenSource.Token);
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Webserver failed to boot up.");
            IsActive = false;
            try
            {
                Host.Dispose();
                RouteController.Dispose();
            }
            catch (Exception disposeEx)
            {
                Plugin.Log.Warning(disposeEx, "Webserver could not release the resources of the failed start.");
            }

            return false;
        }
    }

    public async ValueTask<bool> Stop()
    {
        // Is already stopped
        if (!IsActive)
            return true;

        try
        {
            IsActive = false;
            IsStopping = true;
            Host.Stop();

            // Save our session tokens
            Core.Plugin.SaveConfig();

            // We get a copy, so that the original can be cleaned up successfully
            foreach (var eventServer in EventConnections)
                await eventServer.DisposeAsync();

            lock (ConnectionsLock)
                Volatile.Write(ref Connections, []);
            Host.Dispose();
            RouteController.Dispose();

            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Webserver failed to stop and dispose all resources.");
            return false;
        }
        finally
        {
            // Otherwise a failed stop leaves both Start and Stop buttons disabled for the session.
            IsStopping = false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Stop();
    }

    #region GeneralHandlers
    private static void ExceptionEncountered(object? _, ExceptionEventArgs args)
    {
        Plugin.Log.Error(args.Exception, "Webserver threw an exception.");
    }

    private async Task<bool> DefaultRoute(HttpContextBase ctx)
    {
        return await ctx.Response.Send("Nothing to see here.");
    }

    private async Task CheckAuthenticationCookie(HttpContextBase ctx)
    {
        if (Plugin.Config.WebSessions.Count == 0)
        {
            await RouteController.Redirect(ctx, "/", ("message", Language.Webinterface_Web_InvalidSession));
            return;
        }

        var cookies = WebserverUtil.GetCookieData(ctx.Request.Headers.Get("Cookie") ?? "");
        cookies.TryGetValue(WebinterfaceUtil.SessionCookieName, out var token);
        if (!Plugin.Config.HasWebSession(token, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
            await RouteController.Redirect(ctx, "/", ("message", Language.Webinterface_Web_InvalidSession));

        // Do nothing to let auth pass
    }
    #endregion
}