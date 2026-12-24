using System.Diagnostics;
using System.Numerics;
using ChatTwo.Code;
using ChatTwo.GameFunctions.Types;
using ChatTwo.Resources;
using ChatTwo.Ui.Handler;
using ChatTwo.Util;
using Dalamud.Interface.Style;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Lumina.Extensions;

namespace ChatTwo.Ui;

// One pop-out window holding one or more tabs. Multi-tab pop-outs and per-tab window geometry follow the design of
// AmberPlume/ChatTwo-CN- (b961b51, 6d332bd; EUPL-1.2), reimplemented on this code base.

// Contract: tabs are bound by reference. A settings save replaces every Tab with a clone; the old objects are
//   dropped in PreOpenCheck and ChatLog.AddPopOutsToDraw re-hosts the clones (grouped again by Tab.PopOutGroup).

// Contract: a window with GroupId == Empty keeps the old "{tab name}##popout" name, so ImGui's saved position, docking and
//   Dalamud's window presets for it carry over unchanged. Grouped windows are named after the group instead.
// Contract: position and size are given with FirstUseEver only: what ImGui already knows about the window (its ini entry,
//   a dock) wins, and SetNextWindowPos never undocks it.
public class Popout : Window, IChatWindow
{
    private readonly Plugin Plugin;

    // In Config.Tabs order. Never empty while the window is open.
    private readonly List<Tab> Tabs = [];
    private Tab? Selected;
    private Tab? WantSelected;

    public Guid GroupId { get; private set; }

    private bool Docked;
    private int PushedColourCount;
    private StyleModel? PushedStyle;

    private long FrameTime; // set every frame
    private long LastActivityTime = Environment.TickCount64;

    private readonly string ChatChannelPicker = "chat-popout-channel-picker";
    private const string WindowMenuId = "popout-window-menu";

    public readonly InputHandler InputHandler;

    // This window's own resize clock: ChatLog's belongs to the main window.
    private readonly Stopwatch Resize = new();

    // Geometry last written to the tabs; null until the window has been drawn once.
    private Vector2? SavedPos;
    private Vector2? SavedSize;

    private bool MenuRequested;
    private bool MenuButtonShown;
    private readonly TitleBarButton MenuButton;

    public Vector2 LastWindowPos { get; set; } = Vector2.Zero;
    public Vector2 LastWindowSize { get; set; } = Vector2.Zero;
    public HideState CurrentHideState { get; set; } = HideState.None;
    public Tab? ContextTab => Selected;

    public int TabCount => Tabs.Count;

    // How menus name this window: its tabs, as the tab strip shows them.
    public string Describe() => string.Join(" / ", Tabs.Select(tab => tab.Name));

    public Popout(Plugin plugin, Tab tab, int idx, Guid group, string windowName) : base(windowName)
    {
        Plugin = plugin;
        GroupId = group;
        Tabs.Add(tab);
        Selected = tab;

        InputHandler = new InputHandler(this, plugin, $"ChatLog{idx}-{tab.Name}");

        Size = tab.PopOutSize ?? new Vector2(350, 350);
        SizeCondition = ImGuiCond.FirstUseEver;
        if (tab.PopOutPos is { } pos)
        {
            Position = pos;
            PositionCondition = ImGuiCond.FirstUseEver;
        }

        IsOpen = true;
        RespectCloseHotkey = false;
        DisableWindowSounds = true;

        ChatChannelPicker += $"-{idx}-{tab.Name}";

        MenuButton = new TitleBarButton
        {
            Icon = FontAwesomeIcon.LayerGroup,
            Click = _ => MenuRequested = true,
            ShowTooltip = () => ImGuiUtil.Tooltip(Language.Popout_WindowMenu),
        };
    }

    public bool Contains(Tab tab) => IndexOf(tab) >= 0;

    private int IndexOf(Tab tab)
    {
        for (var i = 0; i < Tabs.Count; i++)
            if (ReferenceEquals(Tabs[i], tab))
                return i;

        return -1;
    }

    /// <summary>
    /// Takes <paramref name="tab"/> into this window. The window gets a group the first time it holds more than its
    /// own tab, so the tabs reopen together; the tab takes over this window's geometry.
    /// </summary>
    internal void Adopt(Tab tab, bool select)
    {
        if (Contains(tab))
            return;

        if (GroupId == Guid.Empty)
        {
            GroupId = Guid.NewGuid();
            foreach (var held in Tabs)
                held.PopOutGroup = GroupId;
        }

        tab.PopOutGroup = GroupId;
        if (SavedPos is { } pos && SavedSize is { } size)
        {
            tab.PopOutPos = pos;
            tab.PopOutSize = size;
        }

        var order = Plugin.Config.Tabs.IndexOf(tab);
        var at = Tabs.Count;
        for (var i = 0; i < Tabs.Count; i++)
        {
            if (Plugin.Config.Tabs.IndexOf(Tabs[i]) > order)
            {
                at = i;
                break;
            }
        }

        Tabs.Insert(at, tab);
        if (select)
            WantSelected = tab;
    }

    /// <summary>Lets go of <paramref name="tab"/>; the window closes once nothing is left in it.</summary>
    internal void Release(Tab tab)
    {
        var i = IndexOf(tab);
        if (i < 0)
            return;

        DropAt(i);
        if (Tabs.Count == 0)
            IsOpen = false;
    }

    private void DropAt(int i)
    {
        var tab = Tabs[i];
        Tabs.RemoveAt(i);

        var windows = Plugin.ChatLog.PopOutWindows;
        if (windows.TryGetValue(tab.Identifier, out var host) && ReferenceEquals(host, this))
            windows.Remove(tab.Identifier);

        if (ReferenceEquals(Selected, tab))
            Selected = Tabs.Count > 0 ? Tabs[Math.Min(i, Tabs.Count - 1)] : null;
        if (ReferenceEquals(WantSelected, tab))
            WantSelected = null;
    }

    public override void PreOpenCheck()
    {
        for (var i = Tabs.Count - 1; i >= 0; i--)
            if (FindLiveIndex(Plugin.Config.Tabs, Tabs[i]) < 0 || !Tabs[i].PopOut)
                DropAt(i);

        if (Tabs.Count == 0)
            IsOpen = false;
    }

    /// <summary>
    /// Index of <paramref name="bound"/> in the live tab list, or -1 once that entry is gone. Matched by
    /// reference, not Identifier: a settings save stores clones that share the Identifier but own a fresh
    /// MessageList, so a window still bound to the old object must let go of it and let ChatLog rehost the clone.
    /// </summary>
    internal static int FindLiveIndex(List<Tab> tabs, Tab bound)
    {
        for (var i = 0; i < tabs.Count; i++)
            if (ReferenceEquals(tabs[i], bound))
                return i;

        return -1;
    }

    public override bool DrawConditions()
    {
        FrameTime = Environment.TickCount64;

        var tab = Selected;
        if (tab == null || Tabs.Count == 0)
            return false;

        var isHidden = tab.IndependentHide
            ? HideStateHelper.HideStateCheck(this, tab.HideInBattle, tab.HideDuringCutscenes, tab.HideWhenNotLoggedIn, false)
            : Plugin.ChatLog.IsHidden;

        if (isHidden)
            return false;

        if (!Plugin.Config.HideWhenInactive || (!Plugin.Config.InactivityHideActiveDuringBattle && Plugin.InBattle) || !tab.UnhideOnActivity)
        {
            LastActivityTime = FrameTime;
            return true;
        }

        // Activity in the shown tab or another of this window's tabs that unhides on activity, this window, or its input.
        var lastActivityTime = Math.Max(tab.LastActivity, LastActivityTime);
        foreach (var other in Tabs)
            if (other.UnhideOnActivity && other.LastActivity > lastActivityTime)
                lastActivityTime = other.LastActivity;
        lastActivityTime = Math.Max(lastActivityTime, InputHandler.LastActivityTime);
        return FrameTime - lastActivityTime <= 1000 * Plugin.Config.InactivityHideTimeout;
    }

    public override void PreDraw()
    {
        // Dalamud's built-in per-window opacity (right-click title bar -> Opacity, and window presets)
        // is applied by base.PreDraw pushing ImGuiStyleVar.Alpha; without this call that slider silently
        // does nothing for this window. It goes first so our own pushes below nest inside it, and
        // base.PostDraw pops last. It multiplies with ChatTwo's own WindowAlpha - intended, they are two
        // independent controls.
        base.PreDraw();

        if (Plugin.Config.KeepInputFocus && InputHandler.Activate)
            ImGui.SetWindowFocus(WindowName);

        // Kept so PostDraw pops exactly the style pushed here, whatever the settings say by then.
        PushedStyle = Plugin.Config is { OverrideStyle: true, ChosenStyle: not null }
            ? StyleModel.GetConfiguredStyles()?.FirstOrDefault(style => style.Name == Plugin.Config.ChosenStyle)
            : null;
        PushedStyle?.Push();

        var tab = Selected ?? Tabs[0];

        Flags = ImGuiWindowFlags.None;
        if (!Plugin.Config.ShowPopOutTitleBar)
            Flags |= ImGuiWindowFlags.NoTitleBar;

        if (!tab.CanMove)
            Flags |= ImGuiWindowFlags.NoMove;

        if (!tab.CanResize)
            Flags |= ImGuiWindowFlags.NoResize;

        // A lone tab under a title bar has nothing to right-click; offered once there is another window to merge into.
        var wantMenuButton = Tabs.Count == 1 && Plugin.Config.ShowPopOutTitleBar && Plugin.ChatLog.PopOutHosts.Count > 1;
        if (wantMenuButton != MenuButtonShown)
        {
            if (wantMenuButton)
                TitleBarButtons.Add(MenuButton);
            else
                TitleBarButtons.Remove(MenuButton);
            MenuButtonShown = wantMenuButton;
        }

        PushedColourCount = 0;
        if (!Docked)
        {
            var alpha = tab.IndependentOpacity ? tab.Opacity : Plugin.Config.WindowAlpha;
            BgAlpha = alpha / 100f;

            // BgAlpha only covers ImGuiCol.WindowBg; the title bar and chat input
            // frame use separate style colours that never respected opacity, so
            // scale them the same way here, after the theme override above.
            var alphaScale = alpha / 100f;
            foreach (var col in OpacityScaledColours)
            {
                var c = ImGui.GetStyle().Colors[(int) col];
                ImGui.PushStyleColor(col, new Vector4(c.X, c.Y, c.Z, c.W * alphaScale));
                PushedColourCount++;
            }
        }
    }

    private static readonly ImGuiCol[] OpacityScaledColours =
    [
        ImGuiCol.TitleBg, ImGuiCol.TitleBgActive, ImGuiCol.FrameBg, ImGuiCol.ChildBg,
        ImGuiCol.Tab, ImGuiCol.TabHovered, ImGuiCol.TabActive, ImGuiCol.TabUnfocused, ImGuiCol.TabUnfocusedActive,
    ];

    public override void Draw()
    {
        if (Tabs.Count == 0)
            return;

        // Applied on the first frame; FirstUseEver would do nothing afterwards anyway.
        Position = null;

        var size = ImGui.GetWindowSize();
        var pos = ImGui.GetWindowPos();
        // Row heights depend on width only; a height-only resize would re-measure the whole log for nothing.
        if (LastWindowSize.X != size.X)
            Resize.Restart();
        LastWindowSize = size;
        LastWindowPos = pos;
        SaveGeometry(pos, size);

        if (ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows))
            LastActivityTime = FrameTime;

        Plugin.ChatLog.NoteTabDragHover(this);

        if (MenuRequested)
        {
            MenuRequested = false;
            ImGui.OpenPopup(WindowMenuId);
        }

        using (var menu = EndScope.Popup(WindowMenuId))
        {
            if (menu.Success && Selected is { } menuTab && DrawTabMenu(menuTab))
                return;
        }

        Tab tab;
        var switched = false;
        if (Tabs.Count == 1)
        {
            tab = Tabs[0];
            Selected = tab;
        }
        else
        {
            var shown = DrawTabStrip();
            if (shown == null)
                return;

            switched = !ReferenceEquals(shown, Selected);
            Selected = tab = shown;
            tab.Unread = 0;
        }

        using var id = new IdScope($"popout-{tab.Identifier}");

        if (Tabs.Count == 1 && !Plugin.Config.ShowPopOutTitleBar)
        {
            ImGui.TextUnformatted(tab.Name);
            using (var menu = EndScope.ContextPopupItem("popout-tab-menu"))
            {
                if (menu.Success && DrawTabMenu(tab))
                    return;
            }

            ImGui.Separator();
        }

        // Without an input row the other computer's tab still shows its status, above the log.
        if (tab.FromOtherComputer && !tab.SupportsInput)
            Plugin.ChatLink?.DrawStatusLine(tab);

        var remainingHeight = tab.SupportsInput
            ? Plugin.ChatLog.GetRemainingHeightForMessageLog(false)
            : ImGui.GetContentRegionAvail().Y;

        Plugin.ChatLog.DrawMessageLog(tab, InputHandler.PayloadHandler, remainingHeight, switched, Resize);

        if (!tab.SupportsInput)
            return;

        if (tab.FromOtherComputer && Plugin.ChatLink is { } link)
        {
            using (new StyleVarScope(ImGuiStyleVar.ItemSpacing, Vector2.Zero))
                link.DrawStatusLine(tab);

            link.DrawChannelPicker(tab);
            ImGui.SameLine();
            var remoteTellSpecial = false;
            InputHandler.DrawInputArea(tab, ImGui.GetContentRegionAvail().X, ref remoteTellSpecial);
            return;
        }

        // A locked channel is forced every frame; an unlocked one only seeds a popout that has no channel yet.
        var channelLocked = tab.Channel is not null && tab.LockChannel;
        if (tab.Channel is not null && (channelLocked || tab.CurrentChannel.Channel is InputChannel.Invalid))
            tab.CurrentChannel.SetChannel(tab.Channel.Value);

        using (new StyleVarScope(ImGuiStyleVar.ItemSpacing, Vector2.Zero))
            Plugin.ChatLog.DrawChannelName(tab);

        if (ImGuiUtil.IconButton(FontAwesomeIcon.Comment) && !channelLocked)
            ImGui.OpenPopup(ChatChannelPicker);

        if (channelLocked && ImGui.IsItemHovered())
            ImGuiUtil.Tooltip(Language.ChatLog_SwitcherDisabled);

        using (var popup = EndScope.Popup(ChatChannelPicker))
        {
            if (popup.Success)
            {
                foreach (var (name, channel) in GetValidPopupChannels())
                    if (ImGui.Selectable(name))
                        tab.CurrentChannel.SetChannel(channel);
            }
        }

        ImGui.SameLine();

        var tellSpecial = false;
        InputHandler.DrawInputArea(tab, ImGui.GetContentRegionAvail().X, ref tellSpecial);
    }

    // The tab strip of a window holding several tabs. Returns the tab to show, or null when there is none or a menu
    // entry moved a tab away this frame (the rest of the window is skipped then).
    private Tab? DrawTabStrip()
    {
        var changed = false;
        Tab? shown = null;
        using (var bar = EndScope.TabBar("##popout-tabs"))
        {
            if (!bar.Success)
                return null;

            for (var i = 0; i < Tabs.Count; i++)
            {
                var tab = Tabs[i];
                var flags = ReferenceEquals(tab, WantSelected) ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
                var showUnread = !ReferenceEquals(tab, Selected) && tab.UnreadMode != UnreadMode.None && tab.Unread != 0;
                using var item = showUnread
                    ? EndScope.TabItem($"{tab.Name} ({tab.Unread})###popout-tab-{tab.Identifier}", flags)
                    : EndScope.TabItem($"{tab.Name}###popout-tab-{tab.Identifier}", flags);
                Plugin.ChatLog.TabDragSource(tab, this);

                using (var menu = EndScope.ContextPopupItem($"popout-tab-menu-{tab.Identifier}"))
                {
                    if (menu.Success && DrawTabMenu(tab))
                    {
                        changed = true;
                        break;
                    }
                }

                if (item.Success)
                    shown = tab;
            }
        }

        WantSelected = null;
        return changed ? null : shown;
    }

    // The right-click menu of one of this window's tabs. True when an entry moved the tab away.
    private bool DrawTabMenu(Tab tab)
    {
        var chatLog = Plugin.ChatLog;
        if (Tabs.Count > 1 && ImGui.Selectable(Language.Popout_Tab_Split))
        {
            chatLog.SplitTab(tab, null);
            return true;
        }

        var hosts = chatLog.PopOutHosts;
        for (var i = 0; i < hosts.Count; i++)
        {
            var host = hosts[i];
            if (ReferenceEquals(host, this) || !host.IsOpen || host.TabCount == 0)
                continue;

            using var hostId = new IdScope($"host-{i}");
            if (ImGui.Selectable(string.Format(Language.ChatLog_Tabs_MoveToPopout, host.Describe())))
            {
                chatLog.MoveTabToWindow(tab, host);
                return true;
            }
        }

        if (ImGui.Selectable(Language.Popout_Tab_Recall))
        {
            chatLog.RecallTab(tab);
            return true;
        }

        ImGui.Separator();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 20f);
        ImGui.TextDisabled(Language.Popout_Tab_DragHelp);
        ImGui.PopTextWrapPos();
        return false;
    }

    // Written to every tab of the window once it stops moving, so whichever of them opens a window later opens it
    // here. A docked window's geometry belongs to its dock.
    private void SaveGeometry(Vector2 pos, Vector2 size)
    {
        if (ImGui.IsWindowDocked() || ImGui.IsMouseDown(ImGuiMouseButton.Left))
            return;

        // Unscaled, the unit Window.Size takes (Dalamud multiplies it by the global scale).
        var unscaled = size / ImGuiHelpers.GlobalScale;
        if (SavedPos == pos && SavedSize == unscaled)
            return;

        // The first reading is where the window opened, not a change worth a save of its own.
        var moved = SavedPos is not null;
        SavedPos = pos;
        SavedSize = unscaled;
        foreach (var tab in Tabs)
        {
            tab.PopOutPos = pos;
            tab.PopOutSize = unscaled;
        }

        if (moved)
            Plugin.DeferredSaveFrames = 60;
    }

    public override void PostDraw()
    {
        // Pop what PreDraw pushed, not what the docked flag says now: it is rewritten just below.
        if (PushedColourCount > 0)
            ImGui.PopStyleColor(PushedColourCount);
        PushedColourCount = 0;

        Docked = ImGui.IsWindowDocked();

        PushedStyle?.Pop();
        PushedStyle = null;

        // Pops the ImGuiStyleVar.Alpha that base.PreDraw pushed; must be last so the
        // style stack unwinds in reverse order.
        base.PostDraw();
    }

    public override void OnClose()
    {
        Plugin.ChatLog.PopOutHosts.Remove(this);
        Plugin.WindowSystem.RemoveWindow(this);

        // Tabs are left only when the user closed the window: they all go back to the main window. Orphans of a
        // settings save were already dropped in PreOpenCheck, so the churn of rebinding never un-pops anything.
        var windows = Plugin.ChatLog.PopOutWindows;
        foreach (var tab in Tabs)
        {
            if (windows.TryGetValue(tab.Identifier, out var host) && ReferenceEquals(host, this))
                windows.Remove(tab.Identifier);

            tab.PopOut = false;

            // Mirror into the settings window's snapshot so saving settings doesn't pop the window straight back out
            // (see SettingsWindow.MirrorTabEdit); only for tabs still in the live list (Contains is a reference check).
            if (Plugin.Config.Tabs.Contains(tab))
                Plugin.SettingsWindow.MirrorTabEdit(tab.Identifier, mirror => mirror.PopOut = false);
        }

        Tabs.Clear();
        Selected = null;

        Plugin.Config.RecalculateMaxUnhideEligibleTabActivity();
        Plugin.SaveConfig();
    }

    private Dictionary<string, InputChannel> GetValidPopupChannels()
    {
        var channels = new Dictionary<string, InputChannel>();
        foreach (var channel in Enum.GetValues<InputChannel>())
        {
            if (channel is InputChannel.Invalid or InputChannel.Tell)
                continue;

            var name = Sheets.LogFilterSheet.FirstOrNull(row => row.LogKind == (byte) channel.ToChatType())?.Name.ToString() ?? channel.ToChatType().Name();
            if (channel.IsLinkshell())
            {
                var lsName = GameFunctions.Chat.GetLinkshellName(channel.LinkshellIndex());
                if (string.IsNullOrWhiteSpace(lsName))
                    continue;

                name += $": {lsName}";
            }

            if (channel.IsCrossLinkshell())
            {
                var lsName = GameFunctions.Chat.GetCrossLinkshellName(channel.LinkshellIndex());
                if (string.IsNullOrWhiteSpace(lsName))
                    continue;

                name += $": {lsName}";
            }

            // Check if the linkshell with this index is registered in
            // the ExtraChat plugin by seeing if the command is
            // registered. The command gets registered only if a
            // linkshell is assigned (and even gets unassigned if the
            // index changes!).
            if (channel.IsExtraChatLinkshell() && !Plugin.CommandManager.Commands.ContainsKey(channel.Prefix()))
                continue;

            channels.Add(name, channel);
        }

        return channels;
    }
}
