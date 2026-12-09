using ChatTwo.Code;
using ChatTwo.Resources;
using ChatTwo.Ui.Handler;
using ChatTwo.Ui.SettingsTabs;
using ChatTwo.Util;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility.Raii;

namespace ChatTwo.Link;

// 「來源＝另一台」分頁的輸入列與狀態列。全部在繪製執行緒（＝framework 主執行緒）上跑。
// 🔴 這裡的頻道選擇只決定「請另一台送到哪個頻道」，不碰這台遊戲的頻道。
internal sealed partial class ChatLink
{
    private const long NoticeMs = 15_000;
    private const long StatusRefreshMs = 500;
    private const string PickerPopup = "chat2-remote-channel-picker";

    /// <summary>每個分頁選的頻道（以 Tab.Identifier 為鍵；設定儲存時分頁會被複製，但 Identifier 不變）。</summary>
    private readonly Dictionary<Guid, Pick> picks = [];

    private sealed record Pick(string Wire, string TellName, uint TellWorld);

    private enum Tone
    {
        Normal,
        Muted,
        Warning,
        Error,
    }

    private (string Text, Tone Tone, long At)? notice;
    private long statusAt;
    private Guid statusTab;
    private string statusText = string.Empty;
    private string statusTooltip = string.Empty;
    private Tone statusTone;

    private void Notice(string text, bool error)
        => notice = (text, error ? Tone.Error : Tone.Normal, Environment.TickCount64);

    private void ShowSendResult(int id, bool ok, string why)
    {
        Plugin.Log.Information(ok ? $"{LogTag} 另一台回報代送 #{id}：已送出。" : $"{LogTag} 另一台回報代送 #{id}：拒絕（{why}）。");
        Notice(ok ? Language.Link_Send_Sent : string.Format(Language.Link_Send_Refused, SendWhyText(why)), !ok);
    }

    internal static string SendWhyText(string code) => code switch
    {
        "channel" => Language.Link_SendWhy_Channel,
        "empty" => Language.Link_SendWhy_Empty,
        "control" => Language.Link_SendWhy_Control,
        "li" => Language.Link_SendWhy_Li,
        "command" => Language.Link_SendWhy_Command,
        "too-long" => Language.Link_SendWhy_TooLong,
        "no-target" => Language.Link_SendWhy_NoTarget,
        "busy" => Language.Link_SendWhy_Busy,
        "off" => Language.Link_SendWhy_Off,
        "not-ready" => Language.Link_SendWhy_NotReady,
        "failed" => Language.Link_SendWhy_Failed,
        "no-channel" => Language.Link_SendWhy_NoChannel,
        _ => code,
    };

    /// <summary>連線失敗原因代碼 → 給人看的一句話。</summary>
    internal string ReasonText(string detail)
    {
        if (detail.StartsWith(LinkReasons.Version, StringComparison.Ordinal))
        {
            var theirs = detail.Length > LinkReasons.Version.Length + 1 ? detail[(LinkReasons.Version.Length + 1)..] : "?";
            return string.Format(Language.Link_Why_Version, theirs, LinkFrames.ProtocolVersion);
        }

        return detail switch
        {
            LinkReasons.UnknownKey => Language.Link_Why_UnknownKey,
            LinkReasons.BadProof or LinkReasons.BadHostProof or LinkReasons.PairMac => Language.Link_Why_BadProof,
            LinkReasons.NotPrivate => Language.Link_Why_NotPrivate,
            LinkReasons.PairDenied => Language.Link_Why_PairDenied,
            LinkReasons.PairCommit => Language.Link_Why_PairCommit,
            LinkReasons.Busy => Language.Link_Why_Busy,
            LinkReasons.NoResponse => string.Format(Language.Link_Why_NoResponse, client?.Host.ToString() ?? string.Empty),
            "" => string.Empty,
            _ => string.Format(Language.Link_Why_Other, detail),
        };
    }

    /// <summary>
    /// 一定要讓使用者看到的問題（兩台版本不同、配對揭露不符）；沒有回空字串。
    /// 這兩種要兩台都動手才會好，所以排在「尚未配對」之前顯示，不被它蓋掉。
    /// </summary>
    internal string LoudProblem()
    {
        var detail = Config.LinkRole == LinkRole.Host
            ? host?.LastRefusal ?? string.Empty
            : client is { State: ClientLinkState.Rejected } c ? c.Detail : string.Empty;
        return detail.StartsWith(LinkReasons.Version, StringComparison.Ordinal) || detail == LinkReasons.PairCommit
            ? detail
            : string.Empty;
    }

    private (string Text, string Tooltip, Tone Tone) ComputeStatus(Tab? tab)
    {
        var c = Config;
        if (!c.LinkEnabled)
            return (Language.Link_State_Off, Language.Link_State_Off_Tip, Tone.Muted);

        string text;
        string tooltip;
        var tone = Tone.Muted;
        if (IsConnected)
        {
            var p = peer;
            if (p is { Share: false })
            {
                text = Language.Link_State_NoShare;
                tooltip = Language.Link_State_NoShare_Tip;
                tone = Tone.Warning;
            }
            else
            {
                text = Language.Link_State_Connected;
                tooltip = p is { AllowSend: false } ? Language.Link_Send_PeerOff : string.Empty;
                tone = Tone.Normal;
            }
        }
        else if (LoudProblem() is { Length: > 0 } problem)
        {
            text = Language.Link_State_Rejected;
            tooltip = ReasonText(problem);
            tone = Tone.Warning;
        }
        else if (!HasKey && client?.State != ClientLinkState.Pairing)
        {
            text = Language.Link_State_NotPaired;
            tooltip = Language.Link_State_NotPaired_Tip;
        }
        else if (c.LinkRole == LinkRole.Host)
        {
            text = HostStartError.Length > 0 ? Language.Link_State_Rejected : Language.Link_State_Waiting;
            tooltip = HostStartError.Length > 0 ? HostStartError : ReasonText(host?.LastRefusal ?? string.Empty);
            tone = HostStartError.Length > 0 ? Tone.Warning : Tone.Muted;
        }
        else if (client == null)
        {
            text = Language.Link_State_Rejected;
            tooltip = ClientConfigError;
            tone = Tone.Warning;
        }
        else if (client.State == ClientLinkState.Rejected)
        {
            text = Language.Link_State_Rejected;
            tooltip = ReasonText(client.Detail);
            tone = Tone.Warning;
        }
        else
        {
            text = Language.Link_State_Disconnected;
            var seconds = (int) Math.Max(0, (client.NextRetryUtc - DateTime.UtcNow).TotalSeconds);
            tooltip = client.Detail.StartsWith("disconnected:", StringComparison.Ordinal)
                ? ReasonText(client.Detail["disconnected:".Length..])
                : ReasonText(client.Detail);
            if (client.State == ClientLinkState.WaitingRetry)
                tooltip += (tooltip.Length > 0 ? "\n" : string.Empty) + string.Format(Language.Link_NextRetry, seconds);
        }

        if (tab == null)
            return (text, tooltip, tone);
        var pick = PickOf(tab);
        var target = pick == null ? Language.Link_State_NoChannel : PickLabel(pick);
        return ($"{text} · {string.Format(Language.Link_State_SendTo, target)}", tooltip, tone);
    }

    private Pick? PickOf(Tab tab) => picks.GetValueOrDefault(tab.Identifier);

    private string PickLabel(Pick pick)
    {
        if (pick.Wire == "reply")
            return Language.Link_Channel_Reply;
        if (pick.Wire == "tell")
            return string.Format(Language.Link_Channel_TellTo, $"{pick.TellName}@{WorldName(pick.TellWorld)}");
        return RemoteSendRules.Find(pick.Wire)?.Type.Name() ?? pick.Wire;
    }

    /// <summary>輸入框的顏色用：要請另一台送到的頻道。沒選回 null。</summary>
    internal ChatType? PickedType(Tab tab) => PickOf(tab) is { } pick ? RemoteSendRules.Find(pick.Wire)?.Type : null;

    /// <summary>分頁上方那一行：狀態＋要送到哪（<paramref name="tab"/> 為 null＝設定頁，只有狀態）；原因放在 tooltip。剛有代送結果時改顯示結果。</summary>
    internal void DrawStatusLine(Tab? tab)
    {
        var now = Environment.TickCount64;
        var tabId = tab?.Identifier ?? Guid.Empty;
        if (now - statusAt >= StatusRefreshMs || statusTab != tabId)
        {
            statusAt = now;
            statusTab = tabId;
            (statusText, statusTooltip, statusTone) = ComputeStatus(tab);
        }

        var text = statusText;
        var tooltip = statusTooltip;
        var tone = statusTone;
        if (notice is { } n && now - n.At < NoticeMs)
        {
            text = n.Text;
            tone = n.Tone;
        }

        var colour = tone switch
        {
            Tone.Muted => ImGui.GetStyle().Colors[(int) ImGuiCol.TextDisabled],
            Tone.Warning => ImGuiColors.DalamudOrange,
            Tone.Error => ImGuiColors.DalamudRed,
            _ => ImGui.GetStyle().Colors[(int) ImGuiCol.Text],
        };

        using (ImRaii.PushColor(ImGuiCol.Text, colour))
            ImGui.TextUnformatted(text);
        if (tooltip.Length > 0 && ImGui.IsItemHovered())
            ImGuiUtil.Tooltip(tooltip);
    }

    /// <summary>頻道按鈕＋選單。只改這個分頁的選擇。</summary>
    internal void DrawChannelPicker(Tab tab)
    {
        if (ImGuiUtil.IconButton(FontAwesomeIcon.Comment, tooltip: Language.Link_Picker_Tooltip))
            ImGui.OpenPopup(PickerPopup);

        using var popup = ImRaii.Popup(PickerPopup);
        if (!popup.Success)
            return;

        var current = PickOf(tab);
        foreach (var channel in RemoteSendRules.All)
        {
            if (channel.Wire == "tell")
                continue;
            var label = channel.Wire == "reply" ? Language.Link_Channel_Reply : channel.Type.Name();
            if (ImGui.Selectable($"{label}##{channel.Wire}", current?.Wire == channel.Wire))
                SetPick(tab, new Pick(channel.Wire, string.Empty, 0));
        }

        if (recentTells.Count == 0)
            return;
        ImGui.Separator();
        foreach (var (name, world) in recentTells)
        {
            var selected = current is { Wire: "tell" } && current.TellName == name && current.TellWorld == world;
            if (ImGui.Selectable(string.Format(Language.Link_Channel_TellTo, $"{name}@{WorldName(world)}"), selected))
                SetPick(tab, new Pick("tell", name, world));
        }
    }

    private void SetPick(Tab tab, Pick pick)
    {
        picks[tab.Identifier] = pick;
        statusAt = 0;
    }

    /// <summary>
    /// 在「來源＝另一台」分頁按 Enter：組成請求送過去。沒送出（沒連上、被這台的檢查擋下）時保留輸入內容。
    /// 🔴 這裡不呼叫任何這台遊戲的送出函式。
    /// </summary>
    internal void Submit(Tab tab, ref string input, SendHandler backlog)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            input = string.Empty;
            return;
        }

        if (connection is not { IsOpen: true } conn)
        {
            Notice(Language.Link_Send_NotConnected, true);
            return;
        }

        if (peer is { AllowSend: false })
        {
            Notice(Language.Link_Send_PeerOff, true);
            return;
        }

        var pick = PickOf(tab);
        if (pick == null && !input.TrimStart().StartsWith('/'))
        {
            Notice(string.Format(Language.Link_Send_Refused, SendWhyText("no-channel")), true);
            return;
        }

        var id = Interlocked.Increment(ref nextRequestId);
        var why = RemoteSendRules.ParseInput(input, pick?.Wire ?? string.Empty, pick?.TellName ?? string.Empty, pick?.TellWorld ?? 0,
            WorldByName, id, out var request);
        if (why != null)
        {
            Notice(string.Format(Language.Link_Send_Refused, SendWhyText(why)), true);
            return;
        }

        conn.Post(LinkJson.Build("send-req", w =>
        {
            w.WriteNumber("id", request.Id);
            w.WriteString("ch", request.Channel);
            w.WriteString("x", request.Text);
            if (request.Channel == "tell")
            {
                w.WriteString("tn", request.TellName);
                w.WriteNumber("tw", request.TellWorld);
            }
        }));
        Plugin.Log.Information($"{LogTag} 請另一台送出聊天 #{request.Id}（頻道 {request.Channel}）。");
        backlog.AddBacklog(input.Trim());
        Notice(Language.Link_Send_Requested, false);
        input = string.Empty;
    }

    private int nextRequestId;

    /// <summary>主機上有人要求配對時的提示與按鈕（設定頁用）。</summary>
    internal void DrawPairingControls()
    {
        var c = Config;
        if (host?.PendingPairing is { } request)
        {
            var seconds = (int) Math.Max(0, (request.ExpiresUtc - DateTime.UtcNow).TotalSeconds);
            ImGuiUtil.WarningText(string.Format(Language.Link_Pair_Request, request.Address, request.Code, seconds));
            if (ImGui.Button(Language.Link_Pair_Allow))
                host.ResolvePairing(true);
            ImGui.SameLine();
            if (ImGui.Button(Language.Link_Pair_Deny))
                host.ResolvePairing(false);
        }

        if (client != null)
        {
            if (client.State == ClientLinkState.Pairing && client.PairCode.Length > 0)
                ImGuiUtil.WarningText(string.Format(Language.Link_Pair_Code, client.PairCode));
            else if (ImGui.Button(Language.Link_Pair_Button))
                client.RequestPairing();
            ImGuiUtil.HelpText(Language.Link_Pair_Help);
        }
        else if (c.LinkEnabled && c.LinkRole == LinkRole.Host && host != null)
        {
            ImGuiUtil.HelpText(Language.Link_Pair_HostHelp);
            if (LocalAddresses.Count > 0)
                ImGuiUtil.NoteText(string.Format(Language.Link_LocalAddresses, string.Join(", ", LocalAddresses)));
        }

        if (HasKey)
        {
            if (ImGuiUtil.CtrlShiftButton(Language.Link_Revoke, Language.Link_Revoke_Help))
                Revoke();
        }
    }
}

/// <summary>設定視窗的「兩台串接」頁。開關類在按儲存後生效；配對、撤銷是立即動作。</summary>
internal sealed class LinkSettings(Plugin plugin, Configuration mutable) : ISettingsTab
{
    public string Name => Language.Link_Tab + "###tabs-link";

    public void Draw(bool changed)
    {
        // The intro hangs off the master switch: the top of the page has nothing else to put an icon next to.
        ImGuiUtil.OptionCheckbox(ref mutable.LinkEnabled, Language.Link_Enable_Name, Language.Link_Intro);
        if (mutable.LinkEnabled)
        {
            using var indent = ImRaii.PushIndent(10.0f);
            ImGui.TextUnformatted(Language.Link_Role_Name);
            if (ImGui.IsItemHovered())
                ImGuiUtil.Tooltip(Language.Link_Role_Help);
            if (ImGui.RadioButton(Language.Link_Role_Host, mutable.LinkRole == LinkRole.Host))
                mutable.LinkRole = LinkRole.Host;
            if (ImGui.IsItemHovered())
                ImGuiUtil.Tooltip(Language.Link_Role_Help);
            if (ImGui.RadioButton(Language.Link_Role_Client, mutable.LinkRole == LinkRole.Client))
                mutable.LinkRole = LinkRole.Client;
            if (ImGui.IsItemHovered())
                ImGuiUtil.Tooltip(Language.Link_Role_Help);

            if (mutable.LinkRole == LinkRole.Client)
            {
                ImGui.TextUnformatted(Language.Link_Address_Name);
                ImGui.SetNextItemWidth(200f * ImGui.GetFontSize() / 16f);
                ImGui.InputText("##link-address", ref mutable.LinkPeerAddress, 64);
                ImGuiUtil.HelpText(Language.Link_Address_Help);
            }

            ImGui.TextUnformatted(Language.Link_Port_Name);
            ImGui.SetNextItemWidth(120f * ImGui.GetFontSize() / 16f);
            if (ImGui.InputInt("##link-port", ref mutable.LinkPort))
                mutable.LinkPort = Math.Clamp(mutable.LinkPort, 1024, 65535);
            ImGuiUtil.HelpText(Language.Link_Port_Help);

            if (mutable.LinkRole == LinkRole.Host)
                DrawBindPicker();

            ImGuiUtil.OptionCheckbox(ref mutable.LinkShareChat, Language.Link_Share_Name, Language.Link_Share_Help);
            ImGuiUtil.OptionCheckbox(ref mutable.LinkAllowRemoteSend, Language.Link_AllowSend_Name, Language.Link_AllowSend_Help);
        }

        ImGuiUtil.NoteText(Language.Link_SaveFirst);
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        var link = plugin.ChatLink;
        if (link == null)
            return;

        if (Plugin.Config.LinkEnabled)
        {
            link.DrawStatusLine(null);
            link.DrawPairingControls();
            ImGui.Spacing();
        }

        if (ImGui.Button(Language.Link_AddTab))
            mutable.Tabs.Add(ChatLink.NewRemoteTab());
        ImGuiUtil.HelpText(Language.Link_AddTab_Help);
    }

    private void DrawBindPicker()
    {
        ImGui.TextUnformatted(Language.Link_Bind_Name);
        plugin.ChatLink?.RefreshLocalAddresses();
        var addresses = plugin.ChatLink?.LocalAddresses ?? [];
        var current = mutable.LinkBindAddress;
        var preview = current.Length == 0 ? Language.Link_Bind_Any
            : addresses.Contains(current) ? current : string.Format(Language.Link_Bind_Missing, current);
        ImGui.SetNextItemWidth(260f * ImGui.GetFontSize() / 16f);
        using (var combo = ImRaii.Combo("##link-bind", preview))
        {
            if (combo.Success)
            {
                if (ImGui.Selectable(Language.Link_Bind_Any, current.Length == 0))
                    mutable.LinkBindAddress = string.Empty;
                foreach (var address in addresses)
                {
                    if (ImGui.Selectable(address, current == address))
                        mutable.LinkBindAddress = address;
                }
            }
        }

        ImGuiUtil.HelpText(Language.Link_Bind_Help);
    }
}
