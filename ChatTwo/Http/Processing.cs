using System.Globalization;
using ChatTwo.Code;
using ChatTwo.Http.MessageProtocol;
using ChatTwo.Link;
using ChatTwo.Util;
using Dalamud.Game.Text.SeStringHandling.Payloads;

namespace ChatTwo.Http;

public class Processing
{
    private readonly HostContext HostContext;

    public Processing(HostContext hostContext)
    {
        HostContext = hostContext;
    }

    public (MessageTemplate[] Name, bool Locked) ReadChannelName(Chunk[] channelName)
    {
        var locked = HostContext.Core.Plugin.CurrentTab is not { Channel: null };
        return (channelName.Select(ProcessChunk).ToArray(), locked);
    }

    public async Task<MessageResponse[]> ReadMessageList()
    {
        var tabMessages = await HostContext.Core.Plugin.CurrentTab.Messages.GetCopy();
        return tabMessages.TakeLast(Plugin.Config.WebinterfaceMaxLinesToSend).Select(ReadMessageContent).ToArray();
    }

    public MessageResponse ReadMessageContent(Message message)
    {
        var response = new MessageResponse
        {
            Id = message.Id,
            Timestamp = message.Date.ToLocalTime().ToString("t", !Plugin.Config.Use24HourClock ? null : CultureInfo.CreateSpecificCulture("es-ES"))
        };

        var partner = TellPartner(message);
        var sender = message.Sender.Select(chunk =>
        {
            var template = ProcessChunk(chunk);
            if (partner != null && ReferenceEquals(chunk.Link, partner))
                template.ReplyTarget = true;
            return template;
        });
        var content = message.Content.Select(ProcessChunk);
        response.Templates = sender.Concat(content).ToArray();

        return response;
    }

    /// <summary>
    /// 私訊（收、發）的對方：寄件者部分的第一個玩家連結。名字不像名字（空白、控制字元、/、@）或伺服器叫不出名字＝null。
    /// </summary>
    public static PlayerPayload? TellPartner(Message message)
    {
        if (message.Code.Type is not (ChatType.TellIncoming or ChatType.TellOutgoing))
            return null;

        foreach (var chunk in message.Sender)
        {
            if (chunk.Link is not PlayerPayload player)
                continue;

            var nameable = Sheets.WorldSheet.TryGetRow(player.World.RowId, out var world) && Sheets.IsPublicOrTaiwan(world);
            return nameable && RemoteSendRules.IsPlausibleName(player.PlayerName) ? player : null;
        }

        return null;
    }

    /// <summary>在本機的標籤頁裡找這則訊息（另一台電腦的標籤頁不算）；拿不到鎖或找不到＝null。任何執行緒。</summary>
    public static Message? FindLocalMessage(Guid id)
    {
        foreach (var tab in Plugin.Config.Tabs)
        {
            if (tab.FromOtherComputer)
                continue;

            using var messages = tab.Messages.TryGetReadOnly(500);
            if (messages == null)
                continue;

            for (var i = messages.Count - 1; i >= 0; i--)
            {
                if (messages[i].Id == id)
                    return messages[i];
            }
        }

        return null;
    }

    private MessageTemplate ProcessChunk(Chunk chunk)
    {
        if (chunk is IconChunk { } icon)
        {
            var iconId = (uint)icon.Icon;
            return IconUtil.GfdFileView.TryGetEntry(iconId, out _) ? new MessageTemplate {PayloadType = WebPayloadType.Icon, IconId = iconId}: MessageTemplate.Empty;
        }

        if (chunk is TextChunk { } text)
        {
            if (chunk.Link is EmotePayload emotePayload && Plugin.Config.ShowEmotes)
            {
                var image = EmoteCache.GetEmote(emotePayload.Code);

                if (image is { Failed: false })
                    return new MessageTemplate { PayloadType = WebPayloadType.CustomEmote, Color = 0, Content = emotePayload.Code };
            }

            var color = text.Foreground;
            if (color == null && text.FallbackColor != null)
            {
                var type = text.FallbackColor.Value;
                color = Plugin.Config.ChatColours.TryGetValue(type, out var col) ? col : type.DefaultColor();
            }

            color ??= 0;

            var userContent = text.Content;
            if (PlayerUtil.ScreenshotMode)
            {
                if (chunk.Link is PlayerPayload playerPayload)
                    userContent = PlayerUtil.HidePlayerInString(userContent, playerPayload.PlayerName, playerPayload.World.RowId);
                else if (Plugin.PlayerState.IsLoaded)
                    userContent = PlayerUtil.HidePlayerInString(userContent, Plugin.PlayerState.CharacterName, Plugin.PlayerState.HomeWorld.RowId);
            }

            var isNotUrl = text.Link is not UriPayload;
            return new MessageTemplate { PayloadType = isNotUrl ? WebPayloadType.RawText : WebPayloadType.CustomUri, Color = color.Value, Content = userContent };
        }

        return MessageTemplate.Empty;
    }

    public async Task<Messages> GetAllMessages()
    {
        var messages = await WebserverUtil.FrameworkWrapper(ReadMessageList);
        return new Messages(messages);
    }

    public SwitchChannel GetCurrentChannel()
    {
        var channel = ReadChannelName(HostContext.Core.Plugin.ChatLog.PreviousChannel);
        return new SwitchChannel(channel);
    }

    public ChannelList GetValidChannels()
    {
        var channels = HostContext.Core.Plugin.ChatLog.GetValidChannels();
        return new ChannelList(channels.ToDictionary(pair => pair.Key, pair => (uint)pair.Value));
    }

    public ChatTab GetCurrentTab()
    {
        var currentTab = HostContext.Core.Plugin.CurrentTab;
        return new ChatTab(currentTab.Name, HostContext.Core.Plugin.LastTab, currentTab.Unread);
    }

    public ChatTabList GetAllTabs()
    {
        var tabs = Plugin.Config.Tabs.Select((tab, idx) => new ChatTab(tab.Name, idx, tab.Unread)).ToArray();
        return new ChatTabList(tabs);
    }
}
