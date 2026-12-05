namespace ChatTwo.Util;

// Contract: each Framework.Update handler of this plugin catches its own exceptions and reports them
// here. Dalamud invokes all of a plugin's Update handlers inside one try, so a handler that throws
// would otherwise skip every handler subscribed after it (ChatLink.Pump, deferred saves) that frame.
internal static class UpdateGuard
{
    // Framework thread only, like the handlers that call in.
    private static readonly Dictionary<string, long> LastLogged = new();

    public static void Report(string handler, Exception ex)
    {
        var now = Environment.TickCount64;
        if (LastLogged.TryGetValue(handler, out var last) && now - last < 30_000)
            return;

        LastLogged[handler] = now;
        Plugin.Log.Error(ex, $"Error in the {handler} frame update (repeats within 30 s are not logged)");
    }
}
