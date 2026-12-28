using ChatTwo.Http.MessageProtocol;
using ChatTwo.Code;
using ChatTwo.GameFunctions.Types;
using ChatTwo.Resources;
using ChatTwo.Ui.Handler;
using ChatTwo.Util;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Plugin.Services;

namespace ChatTwo.Http;

public class ServerCore : IAsyncDisposable
{
    public static readonly HttpClient HttpClient = new();

    public readonly Plugin Plugin;
    public readonly SendHandler SendHandler;
    private readonly HostContext HostContext;

    public ServerCore(Plugin plugin)
    {
        Plugin = plugin;

        SendHandler = new SendHandler(plugin);
        HostContext = new HostContext(this);

        Plugin.Framework.Update += FrameworkUpdate;
    }

    public async ValueTask DisposeAsync()
    {
        HttpClient.Dispose();
        Plugin.Framework.Update -= FrameworkUpdate;
        await HostContext.DisposeAsync();
    }

    private void FrameworkUpdate(IFramework _)
    {
        try
        {
            SendUnreadChanges();
        }
        catch (Exception ex)
        {
            UpdateGuard.Report(nameof(ServerCore), ex);
        }
    }

    private void SendUnreadChanges()
    {
        // Every frame: an index loop, because Index() allocates an iterator and a boxed list enumerator per call.
        var tabs = Plugin.Config.Tabs;
        for (var idx = 0; idx < tabs.Count; idx++)
        {
            var tab = tabs[idx];
            if (tab.Unread == tab.LastSendUnread)
                continue;

            tab.LastSendUnread = tab.Unread;
            foreach (var eventServer in HostContext.EventConnections)
                eventServer.OutboundQueue.Enqueue(new ChatTabUnreadStateEvent(new ChatTabUnreadState(idx, tab.Unread)));
        }
    }

    #region SSE Helper
    public async Task PrepareNewClient(SSEConnection sse)
    {
        // 🔴🔴 新的 SSE 連線是從 HTTP 伺服器的執行緒進來的（RouteController.NewSSEConnection），
        //    而這一支底下兩段都會轉派給 framework 執行緒，並且會讀原生記憶體（通訊貝名稱、截圖模式下的 LocalPlayer）。
        //    卸載期 RunOnFrameworkThread／無延遲的 RunOnTick 會就地在 HTTP 執行緒上跑它們 ＝ 攔不到的 AccessViolation。
        // 🔑 卸載期直接不準備這個客戶端：網頁端只會看到一條沒有初始資料的連線，而遊戲下一刻就要關了。
        // 📌 SendNewLogin() 那條路徑是從 framework 執行緒進來的，閘門不會觸發。
        if (FrameworkUnloadGuard.ShouldSkip("網頁介面初始化新的 SSE 連線"))
            return;

        // This takes long, so keep it outside the next frame
        var messages = await HostContext.Processing.GetAllMessages();

        // Using the bulk message event to clear everything on the client side that may still exist
        await Plugin.Framework.RunOnTick(() =>
        {
            sse.OutboundQueue.Enqueue(new BulkMessagesEvent(messages));

            sse.OutboundQueue.Enqueue(new SwitchChannelEvent(HostContext.Processing.GetCurrentChannel()));
            sse.OutboundQueue.Enqueue(new ChannelListEvent(HostContext.Processing.GetValidChannels()));

            sse.OutboundQueue.Enqueue(new ChatTabSwitchedEvent(HostContext.Processing.GetCurrentTab()));
            sse.OutboundQueue.Enqueue(new ChatTabListEvent(HostContext.Processing.GetAllTabs()));
        });
    }

    /// <summary>給網頁端看的一行提示（不進聊天紀錄，重新整理就不見）。framework 執行緒。</summary>
    public void SendNotice(string text)
    {
        var response = new MessageResponse
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTime.Now.ToString("t", !Plugin.Config.Use24HourClock ? null : System.Globalization.CultureInfo.CreateSpecificCulture("es-ES")),
            Templates = [new MessageTemplate { PayloadType = WebPayloadType.RawText, Color = 0xFF6060FF, Content = text }],
        };
        var notice = new NewMessageEvent(response);
        foreach (var eventServer in HostContext.EventConnections.ToArray())
            eventServer.OutboundQueue.Enqueue(notice);
    }

    public void SendNewMessage(Message message)
    {
        if (!HostContext.IsActive)
            return;

        // 🔴🔴 這一支是從 MessageManager.ProcessPendingMessages 進來的，那是一條自己的背景執行緒，
        //    不是 framework 執行緒。無延遲的 RunOnTick 在卸載期會就地在那條執行緒上執行委派，而
        //    ReadMessageContent → ProcessChunk 在「截圖模式」開著時會讀 Plugin.PlayerState（ObjectTable.LocalPlayer）
        //    ＝ 從別的執行緒對隨時可能被換掉的原生指標解參考，是下面的 catch 攔不到的 AccessViolation。
        // 🔑 卸載期跳過這一則 SSE 推播：客戶端頂多少收到最後一兩行聊天，而它們馬上也會斷線。
        if (FrameworkUnloadGuard.ShouldSkip("網頁介面推播新聊天訊息"))
            return;

        try
        {
            Plugin.Framework.RunOnTick(() =>
            {
                var bundledResponse = new NewMessageEvent(HostContext.Processing.ReadMessageContent(message));
                foreach (var eventServer in HostContext.EventConnections)
                    eventServer.OutboundQueue.Enqueue(bundledResponse);
            });
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Sending message over SSE failed.");
        }
    }

    public void SendBulkMessageList()
    {
        if (!HostContext.IsActive)
            return;

        try
        {
            Plugin.Framework.RunOnTick(() =>
            {
                foreach (var eventServer in HostContext.EventConnections)
                    eventServer.OutboundQueue.Enqueue(new BulkMessagesEvent(new Messages(HostContext.Processing.ReadMessageList().Result)));
            });
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Sending channel switch over SSE failed.");
        }
    }

    public void SendChannelSwitch(Chunk[] channelName)
    {
        if (!HostContext.IsActive)
            return;

        try
        {
            Plugin.Framework.RunOnTick(() =>
            {
                var bundledResponse = new SwitchChannelEvent(new SwitchChannel(HostContext.Processing.ReadChannelName(channelName)));
                foreach (var eventServer in HostContext.EventConnections)
                    eventServer.OutboundQueue.Enqueue(bundledResponse);
            });
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Sending channel switch over SSE failed.");
        }
    }

    public void SendChannelList()
    {
        if (!HostContext.IsActive)
            return;

        try
        {
            Plugin.Framework.RunOnTick(() =>
            {
                var bundledResponse = new ChannelListEvent(HostContext.Processing.GetValidChannels());
                foreach (var eventServer in HostContext.EventConnections)
                    eventServer.OutboundQueue.Enqueue(bundledResponse);
            });
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Sending channel switch over SSE failed.");
        }
    }

    public void SendNewLogin()
    {
        if (!HostContext.IsActive)
            return;

        try
        {
            Plugin.Framework.RunOnTick(async () =>
            {
                foreach (var eventServer in HostContext.EventConnections)
                    await HostContext.Core.PrepareNewClient(eventServer);
            });
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Preparing all clients after login failed.");
        }
    }
    #endregion

    // Also while the server is stopped: stored logins outlive a restart, so a password reset that kept
    // them would let the old sessions back in on the next start. Open streams are ended too: their
    // reconnect then fails the cookie check and the page goes back to the login form.
    public void InvalidateSessions()
    {
        Plugin.Config.ClearAuthTokens();
        foreach (var eventServer in HostContext.EventConnections)
            eventServer.Stop();
        Plugin.SaveConfig();
    }

    /// <summary>
    /// 網頁點私訊的名字：走遊戲內「傳送悄悄話」同一條路（ChatLog.Activated＋TellTarget），之後網頁送的一般文字由
    /// SendChatBox 照這個對象送。framework 執行緒。回 null＝已切換，否則是給網頁看的原因。
    /// </summary>
    public string? ReplyToTell(Message message)
    {
        var tab = Plugin.CurrentTab;
        if (tab.InputDisabled || tab.FromOtherComputer || tab.TellTarget.IsSet() || tab.Channel is not null && tab.LockChannel)
            return Language.Webinterface_TellReply_Locked;

        var partner = Processing.TellPartner(message);
        if (partner == null)
            return Language.Webinterface_TellReply_NoTarget;

        var self = Plugin.PlayerState;
        if (self.IsLoaded && self.HomeWorld.RowId == partner.World.RowId && self.CharacterName == partner.PlayerName)
            return Language.Webinterface_TellReply_NoTarget;

        var target = new TellTarget(partner.PlayerName, partner.World.RowId, message.ContentId, TellReason.Reply);
        Plugin.ChatLog.Activated(new ChatActivatedArgs(new ChannelSwitchInfo(InputChannel.Tell, permanent: true))
        {
            TellReason = TellReason.Reply,
            TellTarget = target,
            FocusInput = false,
        });

        return ReferenceEquals(tab.CurrentChannel.TellTarget, target) ? null : Language.Webinterface_TellReply_NoTarget;
    }

    /// <summary>載入時呼叫一次：舊版存的明文權杖換成雜湊後存檔。</summary>
    public void MigrateLegacySessions()
    {
        try
        {
            if (Plugin.Config.MigrateLegacyAuthTokens(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
            {
                Plugin.SaveConfig();
                Plugin.Log.Information("[Webinterface] 舊版明文登入權杖已改存雜湊（30 天效期）。");
            }
        }
        catch (Exception ex)
        {
            // Runs from the plugin constructor: a failed save must not fail the load.
            Plugin.Log.Error(ex, "[Webinterface] 舊版登入權杖改存雜湊後存檔失敗。");
        }
    }

    public bool IsActive()
    {
        return HostContext is { IsActive: true, Host.IsListening: true };
    }

    public bool IsStopping()
    {
        return HostContext is { IsActive: false, IsStopping: true };
    }


    public bool Start()
    {
        EnsureUsablePassword(notify: true);
        return HostContext.Start();
    }

    /// <summary>
    /// 密碼空白（設定檔被改成空字串或 null）就重產一組、清掉舊工作階段並存檔；<paramref name="notify"/> 時另跳通知。
    /// 載入時與每次啟動網頁介面前都呼叫。
    /// </summary>
    public void EnsureUsablePassword(bool notify)
    {
        var password = WebinterfaceUtil.EnsureUsablePassword(Plugin.Config.WebinterfacePassword, out var regenerated);
        if (!regenerated)
            return;

        Plugin.Config.WebinterfacePassword = password;
        try
        {
            InvalidateSessions();
        }
        catch (Exception ex)
        {
            // Also runs from the plugin constructor: a failed save must not fail the load; the new password is already in effect.
            Plugin.Log.Error(ex, "[Webinterface] 重產密碼後存檔失敗；新密碼這次載入期間有效。");
        }
        Plugin.Log.Information("[Webinterface] 網頁介面密碼是空的，已自動重產新密碼並讓舊的登入失效。");
        if (notify)
            WrapperUtil.AddNotification(Language.Webinterface_EmptyPasswordRegenerated, NotificationType.Warning);
    }

    public bool Run()
    {
        return HostContext.Run();
    }

    public async ValueTask<bool> Stop()
    {
        return await HostContext.Stop();
    }
}