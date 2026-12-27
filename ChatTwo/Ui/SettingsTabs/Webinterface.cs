using System.Numerics;
using ChatTwo.Http;
using ChatTwo.Resources;
using ChatTwo.Util;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Bindings.ImGui;

namespace ChatTwo.Ui.SettingsTabs;

public sealed class Webinterface(Plugin plugin, Configuration mutable) : ISettingsTab
{
    private Plugin Plugin { get; } = plugin;
    private Configuration Mutable { get; } = mutable;
    public string Name => Language.Options_Webinterface_Tab + "###tabs-Webinterface";

    private bool UriResolved;
    private int UriPort;
    private Uri? CachedUri;

    // null = lookup still running. Written by the thread pool, read by Draw: replaced whole, never mutated.
    private volatile List<LanAddress>? LanList;
    private int LanQueryBusy;
    private bool LanQueried;

    private const string QrPopupId = "###chat2-webinterface-qr";
    private string? QrUrl;
    private bool[,]? QrMatrix;
    private bool QrOpenRequested;

    public void Draw(bool changed)
    {
        if (ImGui.CollapsingHeader(Language.Webinterface_UsageNotice, ImGuiTreeNodeFlags.DefaultOpen))
        {
            ImGuiUtil.WrappedTextWithColor(ImGuiColors.DalamudWhite, Language.Options_Webinterface_Warning_Header);
            ImGui.Spacing();
            ImGuiUtil.WrappedTextWithColor(ImGuiColors.DalamudOrange, Language.Options_Webinterface_Warning_Reason);

            ImGui.Spacing();
            ImGui.Spacing();
            ImGuiUtil.WrappedTextWithColor(ImGuiColors.DalamudViolet, Language.Options_Webinterface_Warning_DoNot);
            using (ImRaii.PushIndent(15.0f))
            {
                ImGuiUtil.WrappedTextWithColor(ImGuiColors.DalamudViolet, Language.Options_Webinterface_DoNot_Port);
                ImGuiUtil.WrappedTextWithColor(ImGuiColors.DalamudViolet, Language.Options_Webinterface_DoNot_Share);
                ImGuiUtil.WrappedTextWithColor(ImGuiColors.DalamudViolet, Language.Options_Webinterface_DoNot_Multibox);
            }
            ImGui.Spacing();
            ImGuiUtil.WrappedTextWithColor(ImGuiColors.DalamudOrange, Language.Options_Webinterface_Warning_Support);

            ImGui.Spacing();
        }

        ImGui.Separator();
        ImGui.Spacing();

        ImGuiUtil.OptionCheckbox(ref Mutable.WebinterfaceEnabled, Language.Options_WebinterfaceEnable_Name, Language.Options_WebinterfaceEnable_Description);
        ImGuiUtil.NoteText(Language.Webinterface_SendRules);
        ImGui.Spacing();

        if (!Mutable.WebinterfaceEnabled)
            return;
        ImGui.Spacing();

        ImGuiUtil.OptionCheckbox(ref Mutable.WebinterfaceAutoStart, Language.Options_WebinterfaceAutoStart_Name, Language.Options_WebinterfaceAutoStart_Description);
        ImGui.Spacing();

        if (ImGuiUtil.InputIntVertical(Language.Webinterface_Option_Port_Name, Language.Webinterface_Option_Port_Description, ref Mutable.WebinterfacePort))
            Mutable.WebinterfacePort = Math.Clamp(Mutable.WebinterfacePort, 1024, 49151);
        ImGui.Spacing();

        if (ImGuiUtil.InputIntVertical(Language.Options_WebinterfaceMaxLinesToSend_Name, Language.Options_WebinterfaceMaxLinesToSend_Description, ref Mutable.WebinterfaceMaxLinesToSend))
            Mutable.WebinterfaceMaxLinesToSend = Math.Clamp(Mutable.WebinterfaceMaxLinesToSend, 1, 10_000);
        ImGui.Spacing();

        ImGuiUtil.WrappedTextWithColor(ImGuiColors.DalamudOrange, Language.Webinterface_CurrentPassword);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Mutable.WebinterfacePassword);
        ImGui.SameLine();
        if (ImGuiUtil.IconButton(FontAwesomeIcon.Recycle, tooltip: Language.Webinterface_PasswordReset_Tooltip))
        {
            Mutable.WebinterfacePassword = WebinterfaceUtil.GenerateSimpleAuthCode();
            Plugin.ServerCore.InvalidateSessions();
        }

        ImGui.TextUnformatted(Language.Webinterface_Controls);
        using (ImRaii.PushIndent(10.0f))
        {
            var isActive = Plugin.ServerCore.IsActive();
            using (ImRaii.Disabled(isActive || Plugin.ServerCore.IsStopping()))
            {
                if (ImGui.Button(Language.Webinterface_Button_Start))
                {
                    Task.Run(() =>
                    {
                        var ok = Plugin.ServerCore.Start() && Plugin.ServerCore.Run();
                        if (ok)
                        {
                            WrapperUtil.AddNotification(Language.Webinterface_Start_Success, NotificationType.Success);
                        }
                        else
                        {
                            WrapperUtil.AddNotification(Language.Webinterface_Start_Failed, NotificationType.Error);
                        }
                    });
                }
            }

            ImGui.SameLine();

            using (ImRaii.Disabled(!isActive || Plugin.ServerCore.IsStopping()))
            {
                if (ImGui.Button(Language.Webinterface_Button_Stop))
                {
                    Task.Run(async () =>
                    {
                        var ok = await Plugin.ServerCore.Stop();
                        if (ok)
                            WrapperUtil.AddNotification(Language.Webinterface_Stop_Success, NotificationType.Success);
                        else
                            WrapperUtil.AddNotification(Language.Webinterface_Stop_Failed, NotificationType.Error);
                    });
                }
            }

            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(Language.Webinterface_Controls_Active);
            ImGui.SameLine();
            using (Plugin.FontManager.FontAwesome.Push())
            using (ImRaii.PushColor(ImGuiCol.Text, isActive ? ImGuiColors.HealerGreen : ImGuiColors.DalamudRed))
            {
                ImGui.TextUnformatted(isActive ? FontAwesomeIcon.Check.ToIconString() : FontAwesomeIcon.Times.ToIconString());
            }

            // The host name lookup is a system call: done once per port, not every frame.
            if (!UriResolved || UriPort != Mutable.WebinterfacePort)
            {
                UriPort = Mutable.WebinterfacePort;
                UriResolved = true;
                try {
                    CachedUri = new Uri($"http://{System.Net.Dns.GetHostName()}:{UriPort}/");
                }
                catch(Exception)
                {
                    CachedUri = null;
                }
            }

            DrawLanAddresses(Mutable.WebinterfacePort);

            var uri = CachedUri;

            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(Language.Webinterface_Lan_Hostname);
            ImGui.SameLine();
            if (uri is not null)
            {
                DrawUrlRow(uri, "host");
            }
            else
            {
                ImGui.TextUnformatted(Language.Options_Webinterface_Hostname_Fail);
            }

            DrawQrPopup();

            ImGuiUtil.WrappedTextWithColor(ImGuiColors.HealerGreen, Language.Options_Webinterface_Note);
        }

        ImGui.Spacing();
        ImGui.Spacing();
    }

    private void RefreshLanAddresses()
    {
        if (Interlocked.Exchange(ref LanQueryBusy, 1) != 0)
            return;

        LanList = null;
        Task.Run(() =>
        {
            try
            {
                LanList = LanAddresses.Find();
            }
            catch (Exception ex)
            {
                Plugin.Log.Warning(ex, "[Webinterface] 查詢這台電腦的區網位址失敗。");
                LanList = [];
            }
            finally
            {
                Volatile.Write(ref LanQueryBusy, 0);
            }
        });
    }

    private void DrawLanAddresses(int port)
    {
        if (!LanQueried)
        {
            LanQueried = true;
            RefreshLanAddresses();
        }

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Language.Webinterface_Controls_Url);
        ImGui.SameLine();
        ImGui.TextUnformatted(Language.Webinterface_Lan_Header);
        ImGui.SameLine();
        if (ImGuiUtil.IconButton(FontAwesomeIcon.Sync, "lanRefresh", Language.Webinterface_Lan_Refresh))
            RefreshLanAddresses();
        ImGuiUtil.HelpText(Language.Webinterface_Lan_Help);

        using var indent = ImRaii.PushIndent(10.0f);
        var list = LanList;
        if (list == null)
        {
            ImGuiUtil.NoteText(Language.Webinterface_Lan_Querying);
            return;
        }

        var shown = LanAddresses.ForDisplay(list);
        if (shown.Count == 0)
        {
            ImGuiUtil.WrappedTextWithColor(ImGuiColors.DalamudOrange, $"? {Language.Webinterface_Lan_None}");
            return;
        }

        if (shown.All(a => a.LikelyVirtual))
            ImGuiUtil.WrappedTextWithColor(ImGuiColors.DalamudOrange, Language.Webinterface_Lan_VirtualOnly);

        foreach (var address in shown)
        {
            if (!Uri.TryCreate($"http://{address.Address}:{port}/", UriKind.Absolute, out var uri))
                continue;
            DrawUrlRow(uri, address.Address);
        }
    }

    // The link is built here from a local address and the port setting, never from network input; the
    // scheme check keeps it that way should that ever change.
    private void DrawUrlRow(Uri uri, string id)
    {
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return;

        var text = uri.AbsoluteUri;
        using var idScope = ImRaii.PushId(id);
        var open = ImGui.Selectable(text, false, ImGuiSelectableFlags.None, new Vector2(ImGui.CalcTextSize(text).X, 0));
        ImGui.SameLine();
        open |= ImGuiUtil.IconButton(FontAwesomeIcon.ExternalLinkAlt, "urlOpen", Language.Webinterface_Lan_Open);
        if (open)
            WrapperUtil.TryOpenUri(uri);

        ImGui.SameLine();
        if (ImGuiUtil.IconButton(FontAwesomeIcon.Copy, "urlCopy", Language.Webinterface_Lan_Copy))
        {
            ImGui.SetClipboardText(text);
            WrapperUtil.AddNotification(Language.Webinterface_Lan_Copied, NotificationType.Success);
        }

        ImGui.SameLine();
        if (ImGuiUtil.IconButton(FontAwesomeIcon.Qrcode, "urlQr", Language.Webinterface_Lan_Qr))
        {
            QrUrl = text;
            QrMatrix = QrCode.Encode(text);
            QrOpenRequested = true;
        }
    }

    // Opened here rather than at the button: the row's PushId would give OpenPopup a different id than BeginPopup.
    private void DrawQrPopup()
    {
        if (QrOpenRequested)
        {
            QrOpenRequested = false;
            ImGui.OpenPopup(QrPopupId);
        }

        using var popup = ImRaii.Popup(QrPopupId);
        if (!popup.Success)
            return;

        var matrix = QrMatrix;
        if (matrix == null || QrUrl == null)
        {
            ImGui.TextUnformatted("?");
            return;
        }

        // Black on white with the four-module quiet zone the spec requires, whatever the window theme.
        const int quiet = 4;
        var size = matrix.GetLength(0);
        var cell = MathF.Max(3f, MathF.Round(6f * ImGui.GetFontSize() / 16f));
        var total = (size + quiet * 2) * cell;
        var origin = ImGui.GetCursorScreenPos();
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(origin, origin + new Vector2(total, total), 0xFFFFFFFF);
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                if (!matrix[y, x])
                    continue;
                var min = origin + new Vector2((x + quiet) * cell, (y + quiet) * cell);
                drawList.AddRectFilled(min, min + new Vector2(cell, cell), 0xFF000000);
            }

        ImGui.Dummy(new Vector2(total, total));
        ImGui.TextUnformatted(QrUrl);
        ImGuiUtil.NoteText(Language.Webinterface_Lan_QrHelp);
    }
}
