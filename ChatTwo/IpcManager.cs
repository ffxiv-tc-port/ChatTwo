using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Plugin.Ipc;

namespace ChatTwo;

public sealed class IpcManager : IDisposable
{
    private ICallGateProvider<string> RegisterGate { get; }
    private ICallGateProvider<string, object?> UnregisterGate { get; }
    private ICallGateProvider<object?> AvailableGate { get; }
    private ICallGateProvider<string, PlayerPayload?, ulong, Payload?, SeString?, SeString?, object?> InvokeGate { get; }

    public List<string> Registered { get; } = [];

    public IpcManager()
    {
        RegisterGate = Plugin.Interface.GetIpcProvider<string>("ChatTwo.Register");
        RegisterGate.RegisterFunc(Register);

        AvailableGate = Plugin.Interface.GetIpcProvider<object?>("ChatTwo.Available");

        UnregisterGate = Plugin.Interface.GetIpcProvider<string, object?>("ChatTwo.Unregister");
        UnregisterGate.RegisterAction(Unregister);

        InvokeGate = Plugin.Interface.GetIpcProvider<string, PlayerPayload?, ulong, Payload?, SeString?, SeString?, object?>("ChatTwo.Invoke");

        // Dalamud's SendMessage does not catch subscriber exceptions; here one would fail the plugin load.
        try
        {
            AvailableGate.SendMessage();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "IPC: a ChatTwo.Available subscriber threw");
        }
    }

    public void Invoke(string id, PlayerPayload? sender, ulong contentId, Payload? payload, SeString? senderString, SeString? content)
    {
        try
        {
            InvokeGate.SendMessage(id, sender, contentId, payload, senderString, content);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "IPC: a ChatTwo.Invoke subscriber threw");
        }
    }

    private string Register()
    {
        var id = Guid.NewGuid().ToString();
        Registered.Add(id);
        return id;
    }

    private void Unregister(string id)
    {
        Registered.Remove(id);
    }

    public void Dispose()
    {
        // 建構子用 RegisterAction 註冊，要用配對的 UnregisterAction 才會清掉（UnregisterFunc 只清 Func 那一格）。
        UnregisterGate.UnregisterAction();
        RegisterGate.UnregisterFunc();
        Registered.Clear();
    }
}
