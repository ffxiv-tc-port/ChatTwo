using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using ChatTwo.Code;
using ChatTwo.GameFunctions;
using ChatTwo.GameFunctions.Types;
using ChatTwo.Resources;
using ChatTwo.Ui.Handler;
using ChatTwo.Util;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Interface;
using Dalamud.Interface.Style;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using FFXIVClientStructs.FFXIV.Client.UI;
using Dalamud.Bindings.ImGui;
using Lumina.Extensions;
using TcUiKit;

namespace ChatTwo.Ui.ChatLog;

public partial class ChatLog : Window, IChatWindow
{
    private const string ChatChannelPicker = "chat-channel-picker";

    private readonly Plugin Plugin;
    public readonly InputHandler InputHandler;

    public bool TellSpecial;
    private readonly Stopwatch LastResize = new();

    // Used to detect channel changes for the webinterface
    public Chunk[] PreviousChannel = [];

    private unsafe ImGuiViewport* LastViewport;
    private bool WasDocked;

    private bool DrewThisFrame;

    // Environment.TickCount64 at which an unlocked tab's default channel is re-applied after login; 0 = none pending.
    private long ApplyDefaultChannelAtMs;

    public bool IsHidden;
    public HideState CurrentHideState { get; set; } = HideState.None;

    // Plugin.CurrentTab hands back a throwaway `new Tab()` when LastTab is out of range, so
    // anything written through it is silently lost. Context menus need the real object or null.
    public Tab? ContextTab
    {
        get
        {
            var idx = Plugin.LastTab;
            return idx > -1 && idx < Plugin.Config.Tabs.Count ? Plugin.Config.Tabs[idx] : null;
        }
    }

    public Vector2 LastWindowPos { get; set; } = Vector2.Zero;
    public Vector2 LastWindowSize { get; set; } = Vector2.Zero;

    // Tab -> the pop-out window showing it; several tabs can share one window.
    public readonly Dictionary<Guid, Popout> PopOutWindows = [];
    // Every pop-out window, in the order they were opened.
    internal readonly List<Popout> PopOutHosts = [];

    public ChatLog(Plugin plugin) : base($"{Plugin.PluginName}###chat2")
    {
        Plugin = plugin;

        Size = new Vector2(500, 250);
        SizeCondition = ImGuiCond.FirstUseEver;

        PositionCondition = ImGuiCond.Always;

        IsOpen = true;
        RespectCloseHotkey = false;
        DisableWindowSounds = true;

        InputHandler = new InputHandler(this, plugin, "MainChatLog");

        Plugin.Commands.Register("/clearlog2", "Clear the Chat 2 chat log").Execute += ClearLog;
        Plugin.Commands.Register("/chat2").Execute += ToggleChat;

        Plugin.ClientState.Login += Login;
        Plugin.ClientState.Logout += Logout;

        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostUpdate, "ItemDetail", MoveTooltip);
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostUpdate, "ActionDetail", MoveTooltip);
    }

    public void Dispose()
    {
        Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PostUpdate, "ItemDetail", MoveTooltip);
        Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PostUpdate, "ActionDetail", MoveTooltip);

        Plugin.ClientState.Logout -= Logout;
        Plugin.ClientState.Login -= Login;
        Plugin.Commands.Register("/chat2").Execute -= ToggleChat;
        Plugin.Commands.Register("/clearlog2").Execute -= ClearLog;
    }

    private void Logout(int _, int __)
    {
        // Tabs are wiped on logout so the next character does not inherit this one's messages -
        // FilterAllTabs only ever adds (AddSortPrune dedupes by Message.Id), so nothing else
        // would take them back out. That isolation is precisely what this option turns off.
        if (Plugin.Config.CrossCharacterMessages)
            return;

        Plugin.MessageManager.ClearAllTabs();
    }

    private void Login()
    {
        Plugin.MessageManager.RefillAfterLoginAsync();
        // Delayed because the game restores its own channel during login and would overwrite ours.
        ApplyDefaultChannelAtMs = Environment.TickCount64 + 3000;
    }

    public unsafe void Activated(ChatActivatedArgs args)
    {
        // A tab popped out into its own window has its own InputHandler; the main
        // window's InputHandler is never drawn/focused for it. Route activation to
        // whichever one is actually on screen for the current tab, or the "Enter to
        // chat" hotkey would silently type into (and send from) a hidden/unfocused
        // main-window input box instead of the popout the user is looking at.
        var activeInput = Plugin.CurrentTab.PopOut && PopOutWindows.TryGetValue(Plugin.CurrentTab.Identifier, out var popout)
            ? popout.InputHandler
            : InputHandler;

        TellSpecial = args.TellSpecial;

        if (args.FocusInput)
        {
            activeInput.Activate = true;
            activeInput.PlayedClosingSound = false;
            if (Plugin.Config.PlaySounds)
                UIGlobals.PlaySoundEffect(InputHandler.ChatOpenSfx);
        }

        // Don't set the channel or text content when activating a disabled tab.
        if (Plugin.CurrentTab.InputDisabled)
        {
            // The closing sound would've been immediately played in this case.
            if (args.FocusInput)
                activeInput.PlayedClosingSound = true;
            return;
        }

        if (args.AddIfNotPresent != null && !activeInput.ChatInput.Contains(args.AddIfNotPresent))
        {
            // Replace the full chat input if it's a command
            if (args.AddIfNotPresent.StartsWith('/'))
                activeInput.ChatInput = args.AddIfNotPresent;
            else
                activeInput.ChatInput += args.AddIfNotPresent;
        }

        if (args.Input != null)
        {
            // Replace the full chat input if it's a command
            if (args.Input.StartsWith('/'))
                activeInput.ChatInput = args.Input;
            else
                activeInput.ChatInput += args.Input;
        }

        var (info, reason, target) = (args.ChannelSwitchInfo, args.TellReason, args.TellTarget);

        if (info.Channel != null)
        {
            var targetChannel = info.Channel;
            if (info.Channel is InputChannel.Tell)
            {
                if (info.Rotate != RotateMode.None)
                {
                    var idx = Plugin.CurrentTab.CurrentChannel.TempChannel != InputChannel.Tell
                        ? 0 : info.Rotate == RotateMode.Reverse
                            ? -1 : 1;

                    var tellInfo = Plugin.Functions.Chat.GetTellHistoryInfo(idx);
                    if (tellInfo != null && reason != null)
                        Plugin.CurrentTab.CurrentChannel.TempTellTarget = new TellTarget(tellInfo.Name, (ushort) tellInfo.World, tellInfo.ContentId, reason.Value);
                }
                else
                {
                    Plugin.CurrentTab.CurrentChannel.TellTarget = null;
                    if (target != null)
                    {
                        if (info.Permanent)
                        {
                            Plugin.CurrentTab.CurrentChannel.TellTarget = target;
                        }
                        else
                        {
                            Plugin.CurrentTab.CurrentChannel.UseTempChannel = true;
                            Plugin.CurrentTab.CurrentChannel.TempTellTarget = target;
                        }
                    }
                }
            }
            else
            {
                Plugin.CurrentTab.CurrentChannel.TellTarget = null;
            }

            if (info.Channel is InputChannel.Linkshell1 or InputChannel.CrossLinkshell1 && info.Rotate != RotateMode.None)
            {
                // If any of these operations fail, do nothing.
                if (info.Permanent)
                {
                    // The module->LinkshellCycle reads below dereference the same pointer the Chat.Rotate*History
                    // guards protect, so this needs Chat's shared helper too (try + null check, see Chat.ResolveOrNull).
                    // Degradation: targetChannel becomes null, which routes into the existing "invalid value,
                    // ignoring" path just below. Deliberately not falling back to the unrotated channel: the user
                    // pressed a cycle keybind, so silently selecting linkshell 1 every time would be a wrong answer.
                    var module = Chat.GetUIModuleOrNull("ChatLogActivated/uiModule", "Could not resolve UIModule; the linkshell channel was not rotated");
                    if (module == null)
                    {
                        targetChannel = null;
                    }
                    // Rotate using the game's code.
                    else if (info.Channel == InputChannel.Linkshell1)
                    {
                        Chat.RotateLinkshellHistory(info.Rotate);
                        targetChannel = info.Channel + (uint)module->LinkshellCycle;
                    }
                    else
                    {
                        Chat.RotateCrossLinkshellHistory(info.Rotate);
                        targetChannel = info.Channel + (uint)module->CrossWorldLinkshellCycle;
                    }
                }
                else
                {
                    targetChannel = Chat.ResolveTempInputChannel(Plugin.CurrentTab.CurrentChannel.TempChannel, info.Channel.Value, info.Rotate);
                }
            }

            if (targetChannel == null || !Chat.IsChannelOrExistingLinkshell(targetChannel.Value))
            {
                Plugin.Log.Warning($"Channel was set to an invalid value '{targetChannel}', ignoring");
                return;
            }

            if (info.Permanent)
            {
                Plugin.Functions.Chat.SetChannelWithExtraChat(targetChannel);
            }
            else
            {
                Plugin.CurrentTab.CurrentChannel.UseTempChannel = true;
                Plugin.CurrentTab.CurrentChannel.TempChannel = targetChannel.Value;
            }
        }

        if (info.Text != null && activeInput.ChatInput.Length == 0)
            activeInput.ChatInput = info.Text;
    }

    public float GetRemainingHeightForMessageLog(bool supportsInputPreview)
    {
        var height = ImGui.GetContentRegionAvail().Y - ImGui.CalcTextSize("A").Y * 2 - ImGui.GetStyle().ItemSpacing.Y - ImGui.GetStyle().FramePadding.Y * 2;

        if (supportsInputPreview && Plugin.Config.PreviewPosition is PreviewPosition.Inside)
            height -= Plugin.InputPreview.PreviewHeight;

        return height;
    }

    public void ChangeTab(int index) {
        Plugin.WantedTab = index;
        InputHandler.LastActivityTime = InputHandler.FrameTime;
    }

    public void ChangeTabDelta(int offset)
    {
        if (Plugin.Config.Tabs.Count == 0)
            return;

        var newIndex = (Plugin.LastTab + offset) % Plugin.Config.Tabs.Count;
        while (newIndex < 0)
            newIndex += Plugin.Config.Tabs.Count;
        ChangeTab(newIndex);
    }

    private void TabSwitched(Tab newTab, Tab previousTab)
    {
        // The other computer's tab keeps this game's channel as it is: it only borrows the state for display.
        if (newTab.FromOtherComputer)
        {
            if (newTab.CurrentChannel.Channel is InputChannel.Invalid)
                newTab.CurrentChannel = previousTab.CurrentChannel;

            Plugin.ServerCore.SendNewLogin();
            return;
        }

        // Use the fixed channel if set by the user, or set it to the current tabs channel if this tab wasn't accessed before
        if (newTab.Channel is not null)
            newTab.CurrentChannel.Channel = newTab.Channel.Value;
        else if (newTab.CurrentChannel.Channel is InputChannel.Invalid)
            newTab.CurrentChannel = previousTab.CurrentChannel;

        Plugin.Functions.Chat.SetChannelWithExtraChat(newTab.CurrentChannel.Channel);

        // Inform the webinterface about tab switch
        // TODO implement tabs in the webinterface
        Plugin.ServerCore.SendNewLogin();
    }

    public void BeginFrame()
    {
        DrewThisFrame = false;
        BeginFrameDiag();
    }

    public void FinalizeFrame()
    {
        if (!DrewThisFrame)
            InputHandler.InputFocused = false;

        FinishTabDrag();
    }

    public override unsafe void PreOpenCheck()
    {
        Flags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoFocusOnAppearing;
        if (!Plugin.Config.CanMove)
            Flags |= ImGuiWindowFlags.NoMove;

        if (!Plugin.Config.CanResize)
            Flags |= ImGuiWindowFlags.NoResize;

        if (!Plugin.Config.ShowTitleBar)
            Flags |= ImGuiWindowFlags.NoTitleBar;

        if (LastViewport == ImGuiHelpers.MainViewport.Handle && !WasDocked)
            BgAlpha = Plugin.Config.WindowAlpha / 100f;

        LastViewport = ImGui.GetWindowViewport().Handle;
        WasDocked = ImGui.IsWindowDocked();
    }

    public override bool DrawConditions()
    {
        InputHandler.FrameTime = Environment.TickCount64;
        if (IsHidden)
            return false;

        if (!Plugin.Config.HideWhenInactive || (!Plugin.Config.InactivityHideActiveDuringBattle && Plugin.InBattle) ||  InputHandler.Activate)
        {
            InputHandler.LastActivityTime =  InputHandler.FrameTime;
            return true;
        }

        // Equivalent to taking the max LastActivity over every non-popout tab that has UnhideOnActivity or
        // is the current tab, plus InputHandler.LastActivityTime - without re-scanning Plugin.Config.Tabs
        // every frame. MaxUnhideEligibleTabActivity is the running max for every tab except the
        // "== currentTab" special case (see its comment); the current tab varies frame-to-frame, so it
        // is checked live here, which is O(1).
        var currentTab = Plugin.CurrentTab; // local to avoid calling the getter repeatedly
        var lastActivityTime = Plugin.Config.MaxUnhideEligibleTabActivity;
        if (!currentTab.PopOut && currentTab.LastActivity > lastActivityTime)
            lastActivityTime = currentTab.LastActivity;
        if (InputHandler.LastActivityTime > lastActivityTime)
            lastActivityTime = InputHandler.LastActivityTime;

        return  InputHandler.FrameTime - lastActivityTime <= 1000 * Plugin.Config.InactivityHideTimeout;
    }

    // The visible "New tab | General | ..." strip is a real ImGui tab bar (DrawTabBar uses
    // BeginTabBar/BeginTabItem), not the native title bar: TitleBg/TitleBgActive are kept for when
    // ShowTitleBar is on, but the Tab* colours are what needs scaling for the strip most people see.
    // ChildBg covers the message log itself: DrawMessageLog opens its own child window, which paints
    // its own background independently of the outer window's BgAlpha/WindowBg.
    private static readonly ImGuiCol[] OpacityScaledColours =
    [
        ImGuiCol.TitleBg, ImGuiCol.TitleBgActive, ImGuiCol.FrameBg, ImGuiCol.ChildBg,
        ImGuiCol.Tab, ImGuiCol.TabHovered, ImGuiCol.TabActive, ImGuiCol.TabUnfocused, ImGuiCol.TabUnfocusedActive,
    ];

    public override void PreDraw()
    {
        // Dalamud's built-in per-window opacity (right-click title bar -> Opacity, and window presets)
        // is applied by base.PreDraw pushing ImGuiStyleVar.Alpha; without this call that slider silently
        // does nothing for this window. It goes first so our own pushes below nest inside it, and
        // base.PostDraw pops last. It multiplies with ChatTwo's own WindowAlpha - intended, they are two
        // independent controls.
        base.PreDraw();

        if (Plugin.Config.KeepInputFocus &&  InputHandler.Activate)
            ImGui.SetWindowFocus(WindowName);

        if (Plugin.Config is { OverrideStyle: true, ChosenStyle: not null })
            StyleModel.GetConfiguredStyles()?.FirstOrDefault(style => style.Name == Plugin.Config.ChosenStyle)?.Push();

        // BgAlpha (set in PreOpenCheck) only ever affects ImGuiCol.WindowBg; the
        // title bar and chat input frame use separate style colours that never
        // respected the configured opacity, so scale them the same way here,
        // after any theme override above so this always wins.
        var alphaScale = Plugin.Config.WindowAlpha / 100f;
        foreach (var col in OpacityScaledColours)
        {
            var c = ImGui.GetStyle().Colors[(int) col];
            ImGui.PushStyleColor(col, new Vector4(c.X, c.Y, c.Z, c.W * alphaScale));
        }
    }

    public override void PostDraw()
    {
        ImGui.PopStyleColor(OpacityScaledColours.Length);

        // Set Activate to false after draw to avoid repeatedly trying to focus
        // the text input in a tab with input disabled. The usual way that
        // Activate gets disabled is via the text input callback, but that
        // doesn't get called if the input is disabled.
        if (Plugin.CurrentTab.InputDisabled)
            InputHandler.Activate = false;

        if (Plugin.Config is { OverrideStyle: true, ChosenStyle: not null })
            StyleModel.GetConfiguredStyles()?.FirstOrDefault(style => style.Name == Plugin.Config.ChosenStyle)?.Pop();

        // Pops the ImGuiStyleVar.Alpha that base.PreDraw pushed; must be last so the
        // style stack unwinds in reverse order.
        base.PostDraw();
    }

    public override void OnClose()
    {
        // We force the main log to be always open
        IsOpen = true;
    }

    public override void Draw()
    {
        DrewThisFrame = true;
        try
        {
            NoteTabDragHover(this);
            DrawChatLog();
            AddPopOutsToDraw();
            InputHandler.AutoCompleteHandler.DrawAutoComplete();
        }
        catch (Exception ex)
        {
            // Throttled: a draw failure tends to repeat every frame, each with a full stack trace.
            GameFunctions.Chat.LogErrorThrottled("ChatLog/draw", ex, "Error drawing Chat Log window");
            // Prevent recurring draw failures from constantly trying to grab
            // input focus, which breaks every other ImGui window.
            InputHandler.Activate = false;
        }
    }

    private static bool IsChatMode => Plugin.Config.PreviewPosition is PreviewPosition.Inside or PreviewPosition.Tooltip;
    private unsafe void DrawChatLog()
    {
        // Position change has applied, so we set it to null again
        Position = null;

        var currentSize = ImGui.GetWindowSize();
        // Row heights depend on width only; a height-only resize would re-measure the whole log for nothing.
        var resized = LastWindowSize.X != currentSize.X;
        LastWindowSize = currentSize;
        LastWindowPos = ImGui.GetWindowPos();

        if (resized)
            LastResize.Restart();

        LastViewport = ImGui.GetWindowViewport().Handle;
        WasDocked = ImGui.IsWindowDocked();

        if (IsChatMode && Plugin.InputPreview.IsDrawable)
            Plugin.InputPreview.CalculatePreview();

        if (Plugin.Config.SidebarTabView)
            DrawTabSidebar();
        else
            DrawTabBar();

        var activeTab = Plugin.CurrentTab;

        if (ApplyDefaultChannelAtMs != 0 && Environment.TickCount64 >= ApplyDefaultChannelAtMs)
        {
            // Skipped if the window was hidden for long: switching channel minutes after login would surprise the user.
            var stale = Environment.TickCount64 - ApplyDefaultChannelAtMs > 30_000;
            ApplyDefaultChannelAtMs = 0;
            if (!stale && activeTab.Channel is not null && !activeTab.LockChannel && !activeTab.FromOtherComputer)
                Plugin.Functions.Chat.SetChannelWithExtraChat(activeTab.Channel);
        }

        // This tab has a locked channel, so we force this channel to be always set as current
        var channelLocked = activeTab.Channel is not null && activeTab.LockChannel && !activeTab.FromOtherComputer;
        if (channelLocked)
            activeTab.CurrentChannel.SetChannel(activeTab.Channel!.Value);

        if (Plugin.Config.PreviewPosition is PreviewPosition.Inside && Plugin.InputPreview.IsDrawable)
            Plugin.InputPreview.DrawPreview();

        // A tab showing the other computer has its own status line and channel picker; neither touches this game's channel.
        if (activeTab.FromOtherComputer && Plugin.ChatLink is { } link)
        {
            using (new StyleVarScope(ImGuiStyleVar.ItemSpacing, Vector2.Zero))
                link.DrawStatusLine(activeTab);

            link.DrawChannelPicker(activeTab);
        }
        else
        {
            using (new StyleVarScope(ImGuiStyleVar.ItemSpacing, Vector2.Zero))
                DrawChannelName(activeTab, true);

            if (ImGuiUtil.IconButton(FontAwesomeIcon.Comment) && !channelLocked)
                ImGui.OpenPopup(ChatChannelPicker);

            if (channelLocked && ImGui.IsItemHovered())
                ImGuiUtil.Tooltip(Language.ChatLog_SwitcherDisabled);

            using var popup = EndScope.Popup(ChatChannelPicker);
            if (popup.Success)
            {
                foreach (var (name, channel) in GetValidChannels())
                    if (ImGui.Selectable(name))
                        Plugin.Functions.Chat.SetChannelWithExtraChat(channel);
            }
        }

        ImGui.SameLine();

        var buttonWidth = ImGuiUtil.CalcIconButtonSize().X;
        var showNovice = Plugin.Config.ShowNoviceNetwork && GameFunctions.GameFunctions.IsMentor();
        var buttonsRight = 1 + (showNovice ? 1 : 0) + (Plugin.Config.ShowHideButton ? 1 : 0);
        var inputWidth = ImGui.GetContentRegionAvail().X - buttonWidth * buttonsRight - ImGui.GetStyle().ItemSpacing.X * buttonsRight;
        InputHandler.DrawInputArea(activeTab, inputWidth, ref TellSpecial);

        ImGui.SameLine();

        if (ImGuiUtil.IconButton(FontAwesomeIcon.Cog))
            Plugin.SettingsWindow.Toggle();

        if (Plugin.Config.ShowHideButton)
        {
            ImGui.SameLine();
            if (ImGuiUtil.IconButton(FontAwesomeIcon.EyeSlash))
                UserHide();
        }

        if (ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows))
            InputHandler.LastActivityTime = InputHandler.FrameTime;

        if (!showNovice)
            return;

        ImGui.SameLine();

        if (ImGuiUtil.IconButton(FontAwesomeIcon.Leaf))
            GameFunctions.GameFunctions.ClickNoviceNetworkButton();
    }

    public Dictionary<string, InputChannel> GetValidChannels()
    {
        var channels = new Dictionary<string, InputChannel>();
        foreach (var channel in Enum.GetValues<InputChannel>())
        {
            if (!channel.IsValid())
                continue;

            var name = Sheets.LogFilterSheet.FirstOrNull(row => row.LogKind == (byte) channel.ToChatType())?.Name.ToString() ?? channel.ToChatType().Name();
            if (channel.IsLinkshell())
            {
                var lsName = Chat.GetLinkshellName(channel.LinkshellIndex());
                if (string.IsNullOrWhiteSpace(lsName))
                    continue;

                name += $": {lsName}";
            }

            if (channel.IsCrossLinkshell())
            {
                var lsName = Chat.GetCrossLinkshellName(channel.LinkshellIndex());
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

    private Chunk[] ReadChannelName(Tab activeTab)
    {
        Chunk[] channelNameChunks;
        // Check the temp channel before others
        if (activeTab.CurrentChannel.UseTempChannel)
        {
            if (activeTab.CurrentChannel.TempTellTarget != null && activeTab.CurrentChannel.TempTellTarget.IsSet())
            {
                channelNameChunks = GenerateTellTargetName(activeTab.CurrentChannel.TempTellTarget);
            }
            else
            {
                string name;
                if (activeTab.CurrentChannel.TempChannel.IsLinkshell())
                {
                    var idx = (uint) activeTab.CurrentChannel.TempChannel - (uint) InputChannel.Linkshell1;
                    var lsName = Chat.GetLinkshellName(idx);
                    name = $"LS #{idx + 1}: {lsName}";
                }
                else if (activeTab.CurrentChannel.TempChannel.IsCrossLinkshell())
                {
                    var idx = (uint) activeTab.CurrentChannel.TempChannel - (uint) InputChannel.CrossLinkshell1;
                    var cwlsName = Chat.GetCrossLinkshellName(idx);
                    name = $"CWLS [{idx + 1}]: {cwlsName}";
                }
                else
                {
                    name = activeTab.CurrentChannel.TempChannel.ToChatType().Name();
                }

                channelNameChunks = TextLabelOf(name);
            }
        }
        else if (activeTab.CurrentChannel.TellTarget?.IsSet() == true)
        {
            channelNameChunks = GenerateTellTargetName(activeTab.CurrentChannel.TellTarget);
        }
        else if (activeTab is { Channel: { } channel })
        {
            if (channel == InputChannel.Tell && activeTab.TellTarget.IsSet())
            {
                channelNameChunks = GenerateTellTargetName(activeTab.TellTarget);
            }
            else
            {
                // We cannot lookup ExtraChat channel names from index over
                // IPC so we just don't show the name if it's the tabs channel.
                //
                // We don't call channel.ToChatType().Name() as it has the
                // long name as used in the settings window.
                channelNameChunks = TextLabelOf(channel.IsExtraChatLinkshell() ? $"ECLS [{channel.LinkshellIndex() + 1}]" : channel.ToChatType().Name());
            }
        }
        else if (Plugin.ExtraChat.ChannelOverride is var (overrideName, _))
        {
            // If the current channel is not an ExtraChat Linkshell add a warning for the user
            var warning = activeTab.CurrentChannel.Channel.IsExtraChatLinkshell()
                ? ""
                : $" (Warning: {activeTab.CurrentChannel.Channel.ToChatType().Name()})";

            channelNameChunks = TextLabelOf($"{overrideName}{warning}");
        }
        else if (PlayerUtil.ScreenshotMode && activeTab.CurrentChannel.Channel is InputChannel.Tell && activeTab.CurrentChannel.TellTarget != null)
        {
            if (!string.IsNullOrWhiteSpace(activeTab.CurrentChannel.TellTarget.Name) && activeTab.CurrentChannel.TellTarget.World != 0)
            {
                // Note: don't use HidePlayerInString here because abbreviation settings do not affect this.
                var playerName = PlayerUtil.HashPlayer(activeTab.CurrentChannel.TellTarget.Name, activeTab.CurrentChannel.TellTarget.World);
                var world = Sheets.WorldSheet.TryGetRow(activeTab.CurrentChannel.TellTarget.World, out var worldRow)
                    ? worldRow.Name.ToString()
                    : "???";

                channelNameChunks = TellLabelOf(playerName, world);
            }
            else
            {
                // We still need to censor the name if we couldn't read valid data.
                channelNameChunks = TextLabelOf("Tell");
            }
        }
        else
        {
            channelNameChunks = activeTab.CurrentChannel.Name.Count > 0
                ? ChannelLabelCopy(activeTab.CurrentChannel.Name)
                : TextLabelOf(activeTab.CurrentChannel.Channel.ToChatType().Name());
        }

        return channelNameChunks;
    }

    // Draw thread only. A channel's label list is replaced when the channel changes and never edited in place, so
    // its copy is kept until another list shows up. Nobody writes to the copy.
    private List<Chunk>? ChannelLabelSource;
    private Chunk[] ChannelLabel = [];

    private Chunk[] ChannelLabelCopy(List<Chunk> label)
    {
        if (!ReferenceEquals(label, ChannelLabelSource) || label.Count != ChannelLabel.Length)
        {
            ChannelLabelSource = label;
            ChannelLabel = label.ToArray();
        }

        return ChannelLabel;
    }

    private Chunk[] GenerateTellTargetName(TellTarget tellTarget)
    {
        var playerName = tellTarget.Name;
        if (PlayerUtil.ScreenshotMode)
            // Note: don't use HidePlayerInString here because
            // abbreviation settings do not affect this.
            playerName = PlayerUtil.HashPlayer(tellTarget.Name, tellTarget.World);

        var world = Sheets.WorldSheet.TryGetRow(tellTarget.World, out var worldRow)
            ? worldRow.Name.ToString()
            : "???";

        return TellLabelOf(playerName, world);
    }

    // Draw thread only. Labels below are a function of their text alone and nobody writes to them, so the last one
    // is reused while the text stays the same instead of being rebuilt every frame.
    private string? TextLabelText;
    private Chunk[] TextLabel = [];
    private string? TellLabelName;
    private string? TellLabelWorld;
    private Chunk[] TellLabel = [];

    private Chunk[] TextLabelOf(string text)
    {
        if (TextLabelText != text)
        {
            TextLabelText = text;
            TextLabel = [new TextChunk(ChunkSource.None, null, text)];
        }

        return TextLabel;
    }

    private Chunk[] TellLabelOf(string playerName, string world)
    {
        if (TellLabelName != playerName || TellLabelWorld != world)
        {
            TellLabelName = playerName;
            TellLabelWorld = world;
            TellLabel =
            [
                new TextChunk(ChunkSource.None, null, "Tell "),
                new TextChunk(ChunkSource.None, null, playerName),
                new IconChunk(ChunkSource.None, null, BitmapFontIcon.CrossWorld),
                new TextChunk(ChunkSource.None, null, world),
            ];
        }

        return TellLabel;
    }

    public void UserHide()
    {
        CurrentHideState = HideState.User;
    }

    /// <param name="resize">The resize clock of the window drawing the log; the main window's when omitted.</param>
    public void DrawMessageLog(Tab tab, PayloadHandler handler, float childHeight, bool switchedTab, Stopwatch? resize = null)
    {
        ResizeClock = resize ?? LastResize;
        using var child = EndScope.Child("##chat2-messages", new Vector2(-1, childHeight));
        if (!child.Success)
            return;

        if (handler != InputHandler.PayloadHandler)
            FrameDiag.PopoutTabs++;

        var scrollForSwitch = switchedTab || OwedSwitchScroll == tab.Identifier;
        var drawn = tab.DisplayTimestamp && Plugin.Config.PrettierTimestamps
            ? DrawLogTableStyle(tab, handler, scrollForSwitch)
            : DrawLogNormalStyle(tab, handler, scrollForSwitch);

        if (drawn)
        {
            if (OwedSwitchScroll == tab.Identifier)
                OwedSwitchScroll = null;

            LogEndY[tab.Identifier] = ImGui.GetCursorPosY();
            return;
        }

        // Skipped frame: an empty child would have its scroll clamped to the top next frame, so keep last frame's height.
        var y = ImGui.GetCursorPosY();
        if (LogEndY.TryGetValue(tab.Identifier, out var endY) && endY > y)
            ImGui.Dummy(new Vector2(0, endY - y));

        if (scrollForSwitch)
            OwedSwitchScroll = tab.Identifier;
    }

    // The resize clock DrawMessages consults: set by DrawMessageLog for the window being drawn.
    private Stopwatch? ResizeClock;

    // Draw thread only. Where each tab's log content ended when last drawn, and a tab switch whose scroll is still owed.
    private readonly Dictionary<Guid, float> LogEndY = [];
    private Guid? OwedSwitchScroll;

    // Another thread can hold the list for a while (reloading every tab), so the draw waits at most this long.
    private const int MessageLockTimeoutMs = 3;

    /// <returns>False when the message list was busy: nothing was drawn and nothing is held.</returns>
    private bool DrawLogNormalStyle(Tab tab, PayloadHandler handler, bool switchedTab)
    {
        // Released before the popups below: their actions can edit this list, and the lock is not reentrant.
        var lockStart = Stopwatch.GetTimestamp();
        using (var messages = tab.Messages.TryGetReadOnly(MessageLockTimeoutMs))
        {
            NoteLockWait(lockStart, messages != null);
            if (messages == null)
                return false;

            using (new StyleVarScope(ImGuiStyleVar.ItemSpacing, Vector2.Zero))
                DrawMessages(tab, messages, handler, false);
        }

        if (switchedTab || ImGui.GetScrollY() >= ImGui.GetScrollMaxY())
            ImGui.SetScrollHereY(1f);

        handler.Draw();
        return true;
    }

    /// <returns>False when the message list was busy: nothing was drawn and nothing is held.</returns>
    private bool DrawLogTableStyle(Tab tab, PayloadHandler handler, bool switchedTab)
    {
        // Taken before the table so a busy frame submits no table at all and its column widths stay as they were.
        var lockStart = Stopwatch.GetTimestamp();
        var messages = tab.Messages.TryGetReadOnly(MessageLockTimeoutMs);
        NoteLockWait(lockStart, messages != null);
        if (messages == null)
            return false;

        try
        {
            var compact = Plugin.Config.MoreCompactPretty;
            var oldItemSpacing = ImGui.GetStyle().ItemSpacing;
            var oldCellPadding = ImGui.GetStyle().CellPadding;

            using (new StyleVarScope(ImGuiStyleVar.ItemSpacing, Vector2.Zero))
            using (new StyleVarScope(ImGuiStyleVar.CellPadding, oldCellPadding with { Y = 0 }, compact))
            {
                using var table = EndScope.Table("timestamp-table", 2, ImGuiTableFlags.PreciseWidths);
                if (!table.Success)
                    return true;

                ImGui.TableSetupColumn("timestamps", ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn("messages", ImGuiTableColumnFlags.WidthStretch);

                DrawMessages(tab, messages, handler, true, compact, oldCellPadding.Y);

                // Released before the popups below: their actions can edit this list, and the lock is not reentrant.
                var held = messages;
                messages = null;
                held.Dispose();

                using (new StyleVarScope(ImGuiStyleVar.ItemSpacing, oldItemSpacing))
                using (new StyleVarScope(ImGuiStyleVar.CellPadding, oldCellPadding))
                {
                    // Custom styles can have cellPadding that go above 4, which GetScrollY isn't respecting
                    var cellPaddingOffset = !compact && oldCellPadding.Y > 4f ? oldCellPadding.Y - 4f : 0f;
                    if (switchedTab || ImGui.GetScrollY() + cellPaddingOffset >= ImGui.GetScrollMaxY())
                        ImGui.SetScrollHereY(1f);

                    handler.Draw();
                }
            }
        }
        finally
        {
            messages?.Dispose();
        }

        return true;
    }

    // Draw thread only. A collapsed group draws its " (Nx)" suffix on every frame its first row is drawn, so one chunk
    // per count is kept.
    private readonly Dictionary<int, Chunk[]> CollapsedCounts = [];

    private Chunk[] CollapsedCountChunks(int count)
    {
        if (CollapsedCounts.TryGetValue(count, out var chunks))
            return chunks;

        // A group that keeps growing leaves one entry per count it passed through; start over rather than keep them all.
        if (CollapsedCounts.Count >= 256)
            CollapsedCounts.Clear();

        chunks = [new TextChunk(ChunkSource.None, null, $" ({count}x)") { FallbackColor = ChatType.System, Italic = true }];
        CollapsedCounts[count] = chunks;
        return chunks;
    }

    // Drawn for every row without content. Shared because nothing writes to it: it has no link and no Message, so
    // hover, click and the context menu see the same chunk a fresh one would be.
    private static readonly Chunk[] EmptyContent = [new TextChunk(ChunkSource.Content, null, " ")];

    // Its size under the current font changes with anything that moves line breaks: font, size, scale.
    private static ReadOnlySpan<byte> LayoutProbe => "Wg字 (0x)"u8;

    // Draw thread only. Per message list, the rows of its window and how tall each was when last drawn.
    private readonly ConditionalWeakTable<Tab.MessageList, TabRows> RowsByList = new();

    private sealed class TabRows
    {
        public readonly RowIndex Rows = new();
        public bool Built;
        public Guid Tab;
        public long Edits;
        // Stream index = list index + (list's Pruned - PrunedAtOrigin): stays put while messages leave at the front.
        public long PrunedAtOrigin;
        public int StreamStart;
        public int StreamEnd;
        public bool Collapse;
        public bool Table;
        public float RowPadding;
        public HeadLayout Key;
        public float MaxStampWidth = float.NaN;
    }

    // What a group head's RowLayout depends on that is the same for every row of a frame. A change re-checks every
    // head the way the per-row check would, instead of trusting heights of heads that are passed over unvisited.
    private readonly record struct HeadLayout(float Width, Vector2 FontProbe, float Scale, bool ScreenshotMode, bool ShowEmotes, bool IconsReady, bool Use24HourClock, bool Timestamps);

    private static float AdvanceOf(Message message, Guid tab, float rowPadding)
        => message.Height.TryGetValue(tab, out var height) && height != null ? height.Value + rowPadding : float.NaN;

    // A row the loop must visit itself: it has no height yet, or it was on screen last frame.
    private static bool NeedsVisit(Message message, Guid tab)
        => !message.Height.TryGetValue(tab, out var height) || height == null
           || (message.IsVisible.TryGetValue(tab, out var visible) && visible);

    /// <returns>True when the rows were rebuilt from the whole window.</returns>
    private static bool UpdateRows(TabRows cache, Tab tab, Tab.MessageList.RLockedMessageList messages, int startLine, bool collapse, bool isTable, float rowPadding, bool heightsDropped)
    {
        var rows = cache.Rows;
        var id = tab.Identifier;
        var shift = messages.Pruned - cache.PrunedAtOrigin;
        var newStart = startLine + shift;
        var newEnd = messages.Count + shift;
        var rebuild = heightsDropped || !cache.Built || cache.Tab != id || cache.Edits != messages.Edits || cache.Collapse != collapse
                      || cache.Table != isTable || cache.RowPadding != rowPadding || newStart < cache.StreamStart
                      || newEnd < cache.StreamEnd || newEnd > int.MaxValue;

        if (rebuild)
        {
            rows.Clear();
            cache.Built = true;
            cache.Tab = id;
            cache.Edits = messages.Edits;
            cache.PrunedAtOrigin = messages.Pruned;
            cache.Collapse = collapse;
            cache.Table = isTable;
            cache.RowPadding = rowPadding;
            cache.Key = default;
            shift = 0;
            newStart = startLine;
            newEnd = messages.Count;
            cache.StreamStart = cache.StreamEnd = startLine;
        }

        var s = (int)shift;
        var start = (int)newStart;
        var dropped = 0;
        while (dropped < rows.Count && rows.FirstMessage(dropped) + rows.GroupSize(dropped) <= start)
            dropped++;
        rows.DropFront(dropped);

        var changed = rebuild || dropped > 0;
        if (rows.Count > 0 && rows.FirstMessage(0) < start)
        {
            // A group cut by the window's start: its first message still in the window heads it now.
            rows.TrimFirst(start - rows.FirstMessage(0));
            var head = messages[start - s];
            rows.SetAdvance(0, AdvanceOf(head, id, rowPadding));
            rows.SetForced(0, true);
            changed = true;
        }

        for (var stream = Math.Max(cache.StreamEnd, start); stream < (int)newEnd; stream++)
        {
            var message = messages[stream - s];
            changed = true;
            if (collapse && stream > start && message.Hash == messages[stream - s - 1].Hash)
            {
                rows.GrowLast();
                rows.SetForced(rows.Count - 1, true);
                message.IsVisible[id] = false;
                continue;
            }

            rows.Append(stream, AdvanceOf(message, id, rowPadding), NeedsVisit(message, id) || message.HasRowLayout(id));
        }

        cache.StreamStart = start;
        cache.StreamEnd = (int)newEnd;
        if (changed)
            cache.MaxStampWidth = float.NaN;

        // Heads are checked against their layout on their first visit after a rebuild.
        if (rebuild)
            for (var k = 0; k < rows.HeadCount; k++)
                rows.SetForced(rows.HeadRow(k), true);

        return rebuild;
    }

    // The caller holds the list's lock for the whole call and releases it.
    private void DrawMessages(Tab tab, Tab.MessageList.RLockedMessageList messages, PayloadHandler handler, bool isTable, bool moreCompact = false, float oldCellPaddingY = 0)
    {
        var loopStart = Stopwatch.GetTimestamp();
        int walked = 0, drawn = 0, unmeasured = 0, layoutChanged = 0, dummy = 0, collapsed = 0, passed = 0, runs = 0;
        var reset = false;
        var rebuilt = false;
        try
        {
            var resizeClock = ResizeClock ?? LastResize;
            if (resizeClock is { IsRunning: true, Elapsed.TotalSeconds: > 0.25 })
            {
                resizeClock.Stop();
                resizeClock.Reset();
                reset = true;
            }

            var maxLines = Plugin.Config.MaxLinesToRender;
            var startLine = messages.Count > maxLines ? messages.Count - maxLines : 0;
            if (reset)
            {
                for (var i = startLine; i < messages.Count; i++)
                {
                    messages[i].Height[tab.Identifier] = null;
                    messages[i].IsVisible[tab.Identifier] = false;
                }
            }

            var lastPosY = ImGui.GetCursorPosY();
            var lastTimestamp = string.Empty;

            // The row started last (-1 after a run passed over at once). Its height is measured when the next row starts.
            var prevRow = -1;
            var prevLayout = default(RowLayout);
            var fontProbe = ImGui.CalcTextSize(LayoutProbe);
            var scale = ImGuiHelpers.GlobalScale;
            var hideNames = PlayerUtil.ScreenshotMode;
            var showEmotes = Plugin.Config.ShowEmotes;

            // Until the icon texture loads, icons take no space. Looked up once a group needs it, which also keeps
            // the texture loaded while the groups' rows are skipped instead of drawn.
            bool? iconsReady = null;
            bool IconsReady() => iconsReady ??= Plugin.TextureProvider.GetFromGame(ChunkHandler.IconTexture).GetWrapOrDefault() != null;

            // ImGui rounds positions toward zero, so a line laid out above the top of the screen ends up a pixel taller
            // than on screen; a row's height therefore also depends on which side of that edge it lies. A row ending
            // exactly on the edge may have rounded either way, so it counts as crossing it.
            var toScreen = ImGui.GetCursorScreenPos().Y - ImGui.GetCursorPosY();
            var rowPadding = isTable && !moreCompact ? oldCellPaddingY * 2 : 0;
            static int SideOf(float top, float bottom) => top >= 0 ? 1 : bottom < 0 ? -1 : 0;

            RowLayout LayoutFor(Message row, int size, float width, int side)
            {
                var stamp = !isTable && tab.DisplayTimestamp ? row.TimestampFor(row.Date.ToLocalTime(), Plugin.Config.Use24HourClock).Text : null;
                return new RowLayout(size, width, stamp, fontProbe, scale, hideNames, showEmotes, IconsReady(), side);
            }

            string StampOf(Message row) => row.TimestampFor(row.Date.ToLocalTime(), Plugin.Config.Use24HourClock).Text;

            void DrawTimestampCell(Message row)
            {
                var localTime = row.Date.ToLocalTime();
                var timestamp = row.TimestampFor(localTime, Plugin.Config.Use24HourClock).Text;
                if (!Plugin.Config.HideSameTimestamps || timestamp != lastTimestamp)
                {
                    lastTimestamp = timestamp;
                    ImGui.TextUnformatted(timestamp);

                    // We use an IsItemHovered() check here instead of
                    // just calling Tooltip() to avoid computing the
                    // tooltip string for all visible items on every
                    // frame.
                    if (ImGui.IsItemHovered())
                        ImGuiUtil.Tooltip(localTime.ToString("F"));
                }
                else
                {
                    // Avoids rendering issues caused by emojis in
                    // message content.
                    ImGui.TextUnformatted("");
                }
            }

            var upkeepStart = Stopwatch.GetTimestamp();
            var cache = RowsByList.GetValue(tab.Messages, static _ => new TabRows());
            rebuilt = UpdateRows(cache, tab, messages, startLine, Plugin.Config.CollapseDuplicateMessages, isTable, rowPadding, reset);
            var rows = cache.Rows;
            var shift = (int)(messages.Pruned - cache.PrunedAtOrigin);
            collapsed = messages.Count - startLine - rows.Count;
            NoteUpkeep(upkeepStart);

            // Rows overlapping this band are visited and decide for themselves, as before; the margin covers cell
            // padding and the rounding of positions, so nothing that could be on screen is passed over.
            var margin = ImGui.GetTextLineHeightWithSpacing() * 2 + rowPadding;
            var viewTop = ImGui.GetWindowPos().Y - toScreen;
            var bandTop = viewTop - margin;
            var bandBottom = viewTop + ImGui.GetWindowHeight() + margin;
            var keyChecked = false;

            void CheckHeadLayout()
            {
                float width;
                if (isTable)
                {
                    var cell = ImGui.GetCursorPos();
                    ImGui.TableNextColumn();
                    width = ImGui.GetContentRegionAvail().X;
                    ImGui.TableSetColumnIndex(0);
                    ImGui.SetCursorPos(cell);
                }
                else
                {
                    width = ImGui.GetContentRegionAvail().X;
                }

                // While a resize settles every height is stale and is dropped when it does; re-checking every head
                // on each drag frame would redraw all of them in full.
                if (resizeClock.IsRunning && cache.Key != default)
                    width = cache.Key.Width;

                var key = new HeadLayout(width, fontProbe, scale, hideNames, showEmotes, IconsReady(), Plugin.Config.Use24HourClock, tab.DisplayTimestamp);
                if (key == cache.Key)
                    return;

                cache.Key = key;
                cache.MaxStampWidth = float.NaN;
                for (var k = 0; k < rows.HeadCount; k++)
                {
                    rows.SetForced(rows.HeadRow(k), true);
                    rows.SetStampWidth(rows.HeadRow(k), float.NaN);
                }
            }

            // Widest stamp of any group head: a head passed over in a run still widens the stamp column as if its
            // cell had been drawn.
            float MaxStampWidth()
            {
                if (!float.IsNaN(cache.MaxStampWidth))
                    return cache.MaxStampWidth;

                var max = 0f;
                for (var k = 0; k < rows.HeadCount; k++)
                {
                    var row = rows.HeadRow(k);
                    var width = rows.StampWidth(row);
                    if (float.IsNaN(width))
                    {
                        width = ImGui.CalcTextSize(StampOf(messages[rows.FirstMessage(row) - shift])).X;
                        rows.SetStampWidth(row, width);
                    }

                    max = Math.Max(max, width);
                }

                return cache.MaxStampWidth = max;
            }

            for (var r = 0; r < rows.Count;)
            {
                // go to next row
                if (isTable)
                    ImGui.TableNextColumn();

                // Set the height of the previous row. `lastPosY` is set to
                // the top of the previous row, and the current cursor is at
                // the top of the current row.
                if (prevRow >= 0)
                {
                    var prevMessage = messages[rows.FirstMessage(prevRow) - shift];
                    prevMessage.Height.TryGetValue(tab.Identifier, out var prevHeight);
                    if (prevHeight == null || (prevMessage.IsVisible.TryGetValue(tab.Identifier, out var prevVisible) && prevVisible))
                    {
                        var newHeight = ImGui.GetCursorPosY() - lastPosY;

                        // Remove the padding from the bottom of the previous row and the top of the current row.
                        newHeight -= rowPadding;

                        if (newHeight != 0)
                        {
                            prevMessage.Height[tab.Identifier] = newHeight;
                            prevMessage.SetRowLayout(tab.Identifier, prevLayout with { Side = SideOf(lastPosY + toScreen, ImGui.GetCursorPosY() + toScreen) });
                            rows.SetAdvance(prevRow, newHeight + rowPadding);
                            rows.SetSide(prevRow, prevMessage.RowLayoutSide(tab.Identifier));
                        }
                    }

                    rows.SetForced(prevRow, NeedsVisit(prevMessage, tab.Identifier));
                }
                lastPosY = ImGui.GetCursorPosY();

                if (!keyChecked)
                {
                    keyChecked = true;
                    if (rows.HeadCount > 0)
                        CheckHeadLayout();
                }

                var runEnd = rows.SkipEnd(r, lastPosY, bandTop, bandBottom);

                // A group head now on the other side of the screen's top edge than where it was measured is visited,
                // as the per-row check would redraw and re-measure it there.
                for (var k = rows.FirstHeadFrom(r); runEnd > r && k < rows.HeadCount && rows.HeadRow(k) < runEnd; k++)
                {
                    var head = rows.HeadRow(k);
                    var headTop = lastPosY + (float)rows.Sum(r, head) + toScreen;
                    var headHeight = rows.Advance(head) - rowPadding;
                    if (SideOf(headTop, headTop + headHeight + rowPadding) != rows.Side(head))
                        runEnd = head;
                }

                if (runEnd > r)
                {
                    // One dummy for the whole run: the same space its rows' dummies took one by one.
                    if (isTable)
                    {
                        var lastHead = rows.LastHeadIn(r, runEnd);
                        if (lastHead >= 0)
                        {
                            ImGui.Dummy(new Vector2(MaxStampWidth(), 0));
                            lastTimestamp = StampOf(messages[rows.FirstMessage(lastHead) - shift]);
                        }

                        ImGui.TableNextColumn();
                    }

                    ImGui.Dummy(new Vector2(10f, (float)(rows.Sum(r, runEnd) - rowPadding)));
                    passed += runEnd - r;
                    runs++;
                    prevRow = -1;
                    r = runEnd;
                    continue;
                }

                walked++;
                var rowStart = Stopwatch.GetTimestamp();
                var i = rows.FirstMessage(r) - shift;
                var message = messages[i];
                var groupSize = rows.GroupSize(r);
                prevRow = r;

                // message has rendered once
                // message isn't visible, so render dummy
                message.Height.TryGetValue(tab.Identifier, out var height);
                message.IsVisible.TryGetValue(tab.Identifier, out var visible);
                if (height == null)
                    unmeasured++;
                if (height != null && !visible)
                {
                    var beforeDummy = ImGui.GetCursorPos();

                    // skip to the message column for vis test
                    if (isTable)
                        ImGui.TableNextColumn();

                    var top = lastPosY + toScreen;
                    var side = SideOf(top, top + height.Value + rowPadding);
                    var fits = (groupSize == 1 && !message.HasRowLayout(tab.Identifier))
                               || message.HeightMeasuredUnder(tab.Identifier, LayoutFor(message, groupSize, ImGui.GetContentRegionAvail().X, side));
                    if (fits)
                    {
                        if (groupSize > 1)
                            rows.SetSide(r, side);

                        ImGui.Dummy(new Vector2(10f, height.Value));

                        var nowVisible = ImGui.IsItemVisible();
                        if (!nowVisible)
                        {
                            // A skipped group head still fills its timestamp cell, so the column's width and which repeated
                            // timestamps get hidden stay as they are when its whole row is drawn.
                            if (isTable && groupSize > 1)
                            {
                                ImGui.TableSetColumnIndex(0);
                                ImGui.SetCursorPos(beforeDummy);
                                DrawTimestampCell(message);
                                ImGui.TableNextColumn();
                            }

                            rows.SetForced(r, false);
                            dummy++;
                            NoteRow(rowStart, false, message);
                            r++;
                            continue;
                        }

                        message.IsVisible[tab.Identifier] = nowVisible;
                    }
                    else
                    {
                        // Measured under another layout (group size, width, timestamp, font): draw it in full and measure it again.
                        message.Height[tab.Identifier] = null;
                        rows.SetAdvance(r, float.NaN);
                        layoutChanged++;
                    }

                    if (isTable)
                        ImGui.TableSetColumnIndex(0);

                    ImGui.SetCursorPos(beforeDummy);
                }

                drawn++;
                var rowWidth = isTable ? 0f : ImGui.GetContentRegionAvail().X;
                if (tab.DisplayTimestamp)
                {
                    if (isTable)
                    {
                        DrawTimestampCell(message);
                    }
                    else
                    {
                        var stamp = message.TimestampFor(message.Date.ToLocalTime(), Plugin.Config.Use24HourClock);
                        InputHandler.ChunkHandler.DrawChunk(stamp.Chunk);
                        ImGui.SameLine();
                    }
                }

                if (isTable)
                    ImGui.TableNextColumn();

                var lineWidth = ImGui.GetContentRegionAvail().X;
                prevLayout = groupSize > 1 || message.HasRowLayout(tab.Identifier)
                    ? LayoutFor(message, groupSize, isTable ? lineWidth : rowWidth, 0)
                    : default;
                if (message.Sender.Count > 0)
                {
                    InputHandler.ChunkHandler.DrawChunks(message.Sender, true, handler, lineWidth);
                    ImGui.SameLine();
                }

                // We need to draw something otherwise the item visibility check below won't work.
                if (message.Content.Count == 0)
                    InputHandler.ChunkHandler.DrawChunks(EmptyContent, true, handler, lineWidth);
                else
                    InputHandler.ChunkHandler.DrawChunks(message.Content, true, handler, lineWidth);

                message.IsVisible[tab.Identifier] = ImGui.IsItemVisible();
                rows.SetForced(r, true);

                // The suffix sits on the group's first row, drawn after it the way it always was: before the next row starts.
                if (groupSize > 1)
                {
                    ImGui.SameLine();
                    InputHandler.ChunkHandler.DrawChunks(
                        CollapsedCountChunks(groupSize),
                        true,
                        handler,
                        ImGui.GetContentRegionAvail().X
                    );
                }

                NoteRow(rowStart, true, message);
                r++;
            }
        }
        catch (ApplicationException)
        {
            // Swallowed without a warning as before. A busy message list no longer arrives here: the caller skips the frame.
        }
        catch (Exception ex)
        {
            GameFunctions.Chat.LogWarningThrottled("ChatLog/messageLog", ex, "Error drawing chat log");
        }
        finally
        {
            NoteMessageLoop(loopStart, messages.Count, walked, drawn, unmeasured, layoutChanged, dummy, collapsed, passed, runs, reset, rebuilt, isTable);
        }
    }

    private void DrawTabBar()
    {
        using var tabBar = EndScope.TabBar("##chat2-tabs");
        if (!tabBar.Success)
            return;

        var previousTab = Plugin.CurrentTab;
        for (var tabI = 0; tabI < Plugin.Config.Tabs.Count; tabI++)
        {
            var tab = Plugin.Config.Tabs[tabI];
            if (tab.PopOut)
                continue;

            var showUnread = tabI != Plugin.LastTab && tab.UnreadMode != UnreadMode.None && tab.Unread != 0;
            var flags = ImGuiTabItemFlags.None;
            if (Plugin.WantedTab == tabI)
                flags |= ImGuiTabItemFlags.SetSelected;

            // The count is formatted straight into the label buffer; a separate " (N)" string would be a new one
            // every frame for as long as a background tab has unread lines.
            using var tabItem = showUnread
                ? EndScope.TabItem($"{tab.Name} ({tab.Unread})###log-tab-{tabI}", flags)
                : EndScope.TabItem($"{tab.Name}###log-tab-{tabI}", flags);
            TabDragSource(tab, null);
            DrawTabContextMenu(tab, tabI);

            if (!tabItem.Success)
                continue;

            var hasTabSwitched = Plugin.LastTab != tabI;
            Plugin.LastTab = tabI;

            if (hasTabSwitched)
                TabSwitched(tab, previousTab);

            tab.Unread = 0;
            DrawMessageLog(tab, InputHandler.PayloadHandler, GetRemainingHeightForMessageLog(true), hasTabSwitched);
        }

        Plugin.WantedTab = null;
    }

    private void DrawTabSidebar()
    {
        var currentTab = -1;
        using var tabTable = EndScope.Table("tabs-table", 2, ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.Resizable);
        if (!tabTable.Success)
            return;

        ImGui.TableSetupColumn("tabs", ImGuiTableColumnFlags.WidthStretch, 1);
        ImGui.TableSetupColumn("chat", ImGuiTableColumnFlags.WidthStretch, 4);

        ImGui.TableNextColumn();

        var hasTabSwitched = false;
        var childHeight = GetRemainingHeightForMessageLog(true);
        using (var child = EndScope.Child("##chat2-tab-sidebar", new Vector2(-1, childHeight)))
        {
            if (child.Success)
            {
                var previousTab = Plugin.CurrentTab;
                for (var tabI = 0; tabI < Plugin.Config.Tabs.Count; tabI++)
                {
                    var tab = Plugin.Config.Tabs[tabI];
                    if (tab.PopOut)
                        continue;

                    var showUnread = tabI != Plugin.LastTab && tab.UnreadMode != UnreadMode.None && tab.Unread != 0;
                    var selected = Plugin.LastTab == tabI || Plugin.WantedTab == tabI;
                    var clicked = showUnread
                        ? ImGui.Selectable($"{tab.Name} ({tab.Unread})###log-tab-{tabI}", selected)
                        : ImGui.Selectable($"{tab.Name}###log-tab-{tabI}", selected);
                    TabDragSource(tab, null);
                    DrawTabContextMenu(tab, tabI);

                    if (!clicked && Plugin.WantedTab != tabI)
                        continue;

                    currentTab = tabI;
                    hasTabSwitched = Plugin.LastTab != tabI;
                    Plugin.LastTab = tabI;
                    if (hasTabSwitched)
                        TabSwitched(tab, previousTab);
                }
            }
        }

        ImGui.TableNextColumn();

        if (currentTab == -1 && Plugin.LastTab < Plugin.Config.Tabs.Count)
        {
            currentTab = Plugin.LastTab;
            Plugin.Config.Tabs[currentTab].Unread = 0;
        }

        if (currentTab > -1)
            DrawMessageLog(Plugin.Config.Tabs[currentTab], InputHandler.PayloadHandler, childHeight, hasTabSwitched);

        Plugin.WantedTab = null;
    }

    private void DrawTabContextMenu(Tab tab, int i)
    {
        using var contextMenu = EndScope.ContextPopupItem($"tab-context-menu-{i}");
        if (!contextMenu.Success)
            return;

        var anyChanged = false;
        var tabs = Plugin.Config.Tabs;

        // Everything in this menu edits the live config directly. The settings window keeps its own
        // snapshot of the tab list and copies it back wholesale on Save, so each edit is also mirrored
        // into that snapshot - otherwise pressing Save there would silently undo the change. Mirroring
        // per edit (rather than resyncing the whole snapshot) preserves whatever is unsaved in the
        // settings window. See SettingsWindow.MirrorTabEdit.
        var identifier = tab.Identifier;

        ImGui.SetNextItemWidth(TcUi.Px(250f));
        if (ImGui.InputText("##tab-name", ref tab.Name, 128))
        {
            var name = tab.Name;
            Plugin.SettingsWindow.MirrorTabEdit(identifier, mirror => mirror.Name = name);

            // Typing changes the name on every keystroke: save once the typing stops.
            Plugin.DeferredSaveFrames = 60;
        }

        // The last tab cannot be deleted: with no tabs left, tab switching and the input line lose their target.
        if (ImGuiUtil.IconButton(FontAwesomeIcon.TrashAlt, tooltip: Language.ChatLog_Tabs_Delete) && tabs.Count > 1)
        {
            var index = i; // block-scoped so the closure is only allocated on a click
            Plugin.Config.EditTabs(list => list.RemoveAt(index));
            Plugin.SettingsWindow.MirrorTabRemoval(identifier);
            Plugin.WantedTab = 0;
            Plugin.Config.RecalculateMaxUnhideEligibleTabActivity();

            anyChanged = true;
        }

        ImGui.SameLine();

        var (leftIcon, leftTooltip) = Plugin.Config.SidebarTabView
            ? (FontAwesomeIcon.ArrowUp, Language.ChatLog_Tabs_MoveUp)
            : (FontAwesomeIcon.ArrowLeft, Language.ChatLog_Tabs_MoveLeft);
        if (ImGuiUtil.IconButton(leftIcon, tooltip: leftTooltip) && i > 0)
        {
            var neighbour = tabs[i - 1].Identifier;
            var index = i;
            Plugin.Config.EditTabs(list => (list[index - 1], list[index]) = (list[index], list[index - 1]));
            Plugin.SettingsWindow.MirrorTabSwap(identifier, neighbour);
            ImGui.CloseCurrentPopup();
            anyChanged = true;
        }

        ImGui.SameLine();

        var (rightIcon, rightTooltip) = Plugin.Config.SidebarTabView
            ? (FontAwesomeIcon.ArrowDown, Language.ChatLog_Tabs_MoveDown)
            : (FontAwesomeIcon.ArrowRight, Language.ChatLog_Tabs_MoveRight);
        if (ImGuiUtil.IconButton(rightIcon, tooltip: rightTooltip) && i < tabs.Count - 1)
        {
            var neighbour = tabs[i + 1].Identifier;
            var index = i;
            Plugin.Config.EditTabs(list => (list[index + 1], list[index]) = (list[index], list[index + 1]));
            Plugin.SettingsWindow.MirrorTabSwap(identifier, neighbour);
            ImGui.CloseCurrentPopup();
            anyChanged = true;
        }

        ImGui.SameLine();
        if (ImGuiUtil.IconButton(FontAwesomeIcon.WindowRestore, tooltip: Language.ChatLog_Tabs_PopOut))
        {
            tab.PopOut = true;
            Plugin.SettingsWindow.MirrorTabEdit(identifier, mirror => mirror.PopOut = true);
            Plugin.Config.RecalculateMaxUnhideEligibleTabActivity();
            anyChanged = true;
        }

        ImGui.SameLine();
        if (ImGuiUtil.IconButton(FontAwesomeIcon.History, tooltip: Language.DbViewer_OpenTab_Tooltip))
        {
            Plugin.DbViewer.OpenWithChannels(tab.SelectedChannels.Keys);
            ImGui.CloseCurrentPopup();
        }

        if (!anyChanged && DrawMoveToPopoutEntries(tab))
            return;

        if (anyChanged)
            Plugin.SaveConfig();
    }

}
