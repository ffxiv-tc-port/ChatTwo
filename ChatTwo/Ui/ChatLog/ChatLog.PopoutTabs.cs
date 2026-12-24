using System.Numerics;
using ChatTwo.Resources;
using ChatTwo.Util;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using TcUiKit;

namespace ChatTwo.Ui.ChatLog;

// Which pop-out window shows which tab: opening windows for popped-out tabs, moving tabs between windows (menus and
// dragging a tab), and splitting them off. Draw thread only.
public partial class ChatLog
{
    // The tab being dragged and the window it was dragged from (null = the main window). Managed objects only.
    private Tab? DragTab;
    private Popout? DragFrom;
    private Window? DragOver;
    private bool DragOverSource;
    private int DragSeenFrame;

    private void AddPopOutsToDraw()
    {
        var tabs = Plugin.Config.Tabs;
        for (var i = 0; i < tabs.Count; i++)
        {
            var tab = tabs[i];
            if (!tab.PopOut || PopOutWindows.ContainsKey(tab.Identifier))
                continue;

            var host = FindHost(tab.PopOutGroup);
            if (host != null)
            {
                host.Adopt(tab, select: false);
                PopOutWindows.Add(tab.Identifier, host);
                continue;
            }

            var group = tab.PopOutGroup;
            var name = PopoutWindowName(tab, ref group);
            tab.PopOutGroup = group;

            var window = new Popout(Plugin, tab, i, group, name);
            Plugin.WindowSystem.AddWindow(window);
            PopOutHosts.Add(window);
            PopOutWindows.Add(tab.Identifier, window);
        }
    }

    private Popout? FindHost(Guid group)
    {
        if (group == Guid.Empty)
            return null;

        foreach (var host in PopOutHosts)
            if (host.GroupId == group && host.IsOpen && host.TabCount > 0)
                return host;

        return null;
    }

    // An ungrouped window keeps the name pop-outs always had (ImGui and Dalamud key their saved state on it); a
    // taken name, e.g. two tabs with the same name, moves the window into a group of its own.
    private string PopoutWindowName(Tab anchor, ref Guid group)
    {
        if (group == Guid.Empty)
        {
            var legacy = $"{anchor.Name}##popout";
            if (!WindowNameTaken(legacy))
                return legacy;

            group = Guid.NewGuid();
        }

        var grouped = $"{anchor.Name}###chat2-popout-{group:N}";
        if (!WindowNameTaken(grouped))
            return grouped;

        group = Guid.NewGuid();
        return $"{anchor.Name}###chat2-popout-{group:N}";
    }

    // Compared by ImGui id: with "###" only the part from there on counts.
    private bool WindowNameTaken(string name)
    {
        var id = IdPart(name);
        foreach (var window in Plugin.WindowSystem.Windows)
            if (IdPart(window.WindowName).SequenceEqual(id))
                return true;

        return false;

        static ReadOnlySpan<char> IdPart(string windowName)
        {
            var at = windowName.IndexOf("###", StringComparison.Ordinal);
            return at >= 0 ? windowName.AsSpan(at) : windowName.AsSpan();
        }
    }

    /// <summary>Moves <paramref name="tab"/>, from the main window or another pop-out, into <paramref name="target"/>.</summary>
    internal void MoveTabToWindow(Tab tab, Popout target)
    {
        if (!target.IsOpen || target.TabCount == 0 || target.Contains(tab) || Popout.FindLiveIndex(Plugin.Config.Tabs, tab) < 0)
            return;

        DetachFromHost(tab);
        SetPoppedOut(tab, true);
        target.Adopt(tab, select: true);
        PopOutWindows[tab.Identifier] = target;
        LayoutChanged();
    }

    /// <summary>
    /// Gives <paramref name="tab"/> a pop-out window of its own: at <paramref name="dropAt"/> (screen position) when
    /// dragged there, otherwise next to the window it leaves. The window opens on the next frame.
    /// </summary>
    internal void SplitTab(Tab tab, Vector2? dropAt)
    {
        if (Popout.FindLiveIndex(Plugin.Config.Tabs, tab) < 0)
            return;

        PopOutWindows.TryGetValue(tab.Identifier, out var from);
        DetachFromHost(tab);
        SetPoppedOut(tab, true);

        // A fresh group gives the new window a name ImGui has no saved position for, so the one set here applies.
        tab.PopOutGroup = Guid.NewGuid();
        if (dropAt is { } at)
            tab.PopOutPos = at - new Vector2(TcUi.Px(40f), ImGui.GetFrameHeight() * 0.5f);
        else if (from != null)
            tab.PopOutPos = from.LastWindowPos + new Vector2(TcUi.Px(30f));

        LayoutChanged();
    }

    /// <summary>Puts <paramref name="tab"/> back into the main window.</summary>
    internal void RecallTab(Tab tab)
    {
        if (Popout.FindLiveIndex(Plugin.Config.Tabs, tab) < 0)
            return;

        DetachFromHost(tab);
        SetPoppedOut(tab, false);
        LayoutChanged();
    }

    private void DetachFromHost(Tab tab)
    {
        if (PopOutWindows.TryGetValue(tab.Identifier, out var host))
            host.Release(tab);
    }

    private void SetPoppedOut(Tab tab, bool popOut)
    {
        if (tab.PopOut == popOut)
            return;

        tab.PopOut = popOut;
        // See SettingsWindow.MirrorTabEdit: without it, saving the settings window would undo this.
        Plugin.SettingsWindow.MirrorTabEdit(tab.Identifier, mirror => mirror.PopOut = popOut);
    }

    private void LayoutChanged()
    {
        Plugin.Config.RecalculateMaxUnhideEligibleTabActivity();
        Plugin.SaveConfig();
    }

    // Entries of the main window's tab menu that move the tab into an open pop-out. True when one was picked.
    private bool DrawMoveToPopoutEntries(Tab tab)
    {
        var any = false;
        for (var i = 0; i < PopOutHosts.Count; i++)
        {
            var host = PopOutHosts[i];
            if (!host.IsOpen || host.TabCount == 0)
                continue;

            if (!any)
            {
                ImGui.Separator();
                any = true;
            }

            using var hostId = new IdScope($"host-{i}");
            if (ImGui.Selectable(string.Format(Language.ChatLog_Tabs_MoveToPopout, host.Describe())))
            {
                MoveTabToWindow(tab, host);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Call right after drawing a tab's tab item or selectable. Starts dragging it once the held item is dragged,
    /// and keeps the drag alive for as long as the tab is still drawn.
    /// </summary>
    internal void TabDragSource(Tab tab, Popout? from)
    {
        if (DragTab == null)
        {
            if (!ImGui.IsItemActive() || !ImGui.IsMouseDragging(ImGuiMouseButton.Left))
                return;

            DragTab = tab;
            DragFrom = from;
        }

        if (!ReferenceEquals(DragTab, tab))
            return;

        DragSeenFrame = ImGui.GetFrameCount();
        if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
            ImGuiUtil.Tooltip(tab.Name);
    }

    /// <summary>Call at the top level of a chat window's Draw: records it as the drop target while a tab is dragged over it.</summary>
    internal void NoteTabDragHover(Window window)
    {
        if (DragTab == null)
            return;

        const ImGuiHoveredFlags flags = ImGuiHoveredFlags.RootAndChildWindows | ImGuiHoveredFlags.AllowWhenBlockedByActiveItem;
        if (!ImGui.IsWindowHovered(flags))
            return;

        if (ReferenceEquals(window, DragFrom) || (DragFrom == null && ReferenceEquals(window, this)))
        {
            DragOverSource = true;
            return;
        }

        DragOver = window;
        var min = ImGui.GetWindowPos();
        var max = min + ImGui.GetWindowSize();
        ImGui.GetForegroundDrawList(ImGui.GetWindowViewport())
            .AddRect(min, max, ImGui.GetColorU32(ImGuiCol.DragDropTarget), 0f, ImDrawFlags.None, 2f * ImGuiHelpers.GlobalScale);
    }

    // After every window has drawn: on release, a tab dropped on another pop-out joins it, one dropped on the main
    // window goes back there, and one dropped outside every chat window gets a window of its own.
    private void FinishTabDrag()
    {
        if (DragTab == null)
            return;

        var tab = DragTab;
        var from = DragFrom;
        var over = DragOver;
        var overSource = DragOverSource;
        DragOver = null;
        DragOverSource = false;

        // The source stopped drawing the tab (hidden, closed, loading screen): nothing to drop.
        var alive = DragSeenFrame == ImGui.GetFrameCount();
        if (alive && ImGui.IsMouseDown(ImGuiMouseButton.Left))
            return;

        DragTab = null;
        DragFrom = null;
        if (!alive || overSource)
            return;

        try
        {
            switch (over)
            {
                case Popout target:
                    MoveTabToWindow(tab, target);
                    break;
                case ChatLog when from != null:
                    RecallTab(tab);
                    break;
                case null when from == null || from.TabCount > 1:
                    SplitTab(tab, ImGui.GetMousePos());
                    break;
            }
        }
        catch (Exception ex)
        {
            // Runs after WindowSystem.Draw: an exception escaping Plugin.Draw would stop Chat 2 drawing for the session.
            GameFunctions.Chat.LogErrorThrottled("ChatLog/tabDrag", ex, "Error moving a dragged tab");
        }
    }
}
