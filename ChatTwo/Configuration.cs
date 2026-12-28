using System.Collections;
using System.Numerics;
using ChatTwo.Code;
using ChatTwo.GameFunctions.Types;
using ChatTwo.Resources;
using ChatTwo.Util;
using Dalamud;
using Dalamud.Configuration;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface.FontIdentifier;
using Dalamud.Bindings.ImGui;
using Lumina.Text.ReadOnly;

namespace ChatTwo;

[Serializable]
public class ConfigKeyBind
{
    public ModifierFlag Modifier;
    public VirtualKey Key;

    public override string ToString()
    {
        var modString = "";
        if (Modifier.HasFlag(ModifierFlag.Ctrl))
            modString += Language.Keybind_Modifier_Ctrl + " + ";
        if (Modifier.HasFlag(ModifierFlag.Shift))
            modString += Language.Keybind_Modifier_Shift + " + ";
        if (Modifier.HasFlag(ModifierFlag.Alt))
            modString += Language.Keybind_Modifier_Alt + " + ";
        return modString+Key.GetFancyName();
    }
}

[Serializable]
public enum MigrationStatus
{
    NotStarted,
    Started,
    Copied,
    Failed,
    Finished,
}

[Serializable]
public class Configuration : IPluginConfiguration
{
    private const int LatestVersion = 6;

    public int Version { get; set; } = LatestVersion;

    public bool HideChat = true;
    public bool HideDuringCutscenes = true;
    public bool HideWhenNotLoggedIn = true;
    public bool HideWhenUiHidden = true;
    public bool HideInLoadingScreens;
    public bool HideInBattle;
    public bool HideWhenInactive;
    public int InactivityHideTimeout = 10;
    public bool InactivityHideActiveDuringBattle = true;

    [Obsolete("Use InactivityHideChannelsV2 instead")]
    public Dictionary<ChatType, ChatSource> InactivityHideChannels = [];

    public Dictionary<ChatType, (ChatSource, ChatSource)> InactivityHideChannelsV2 = [];
    public bool InactivityHideExtraChatAll = true;
    public HashSet<Guid> InactivityHideExtraChatChannels = [];
    public bool ShowHideButton = true;
    public bool NativeItemTooltips = true;
    public bool PrettierTimestamps = true;
    public bool MoreCompactPretty;
    public bool HideSameTimestamps;
    public bool ShowNoviceNetwork;
    public bool SidebarTabView;
    public bool PrintChangelog = true;
    public bool OnlyPreviewIf;
    public int PreviewMinimum = 1;
    public PreviewPosition PreviewPosition = PreviewPosition.Inside;
    public CommandHelpSide CommandHelpSide = CommandHelpSide.None;
    public KeybindMode KeybindMode = KeybindMode.Strict;
    public LanguageOverride LanguageOverride = LanguageOverride.None;
    public bool CanMove = true;
    public bool CanResize = true;
    public bool ShowTitleBar;
    public bool ShowPopOutTitleBar = true;
    public bool DatabaseBattleMessages;
    public bool DatabaseGatherCraftMessages;
    public bool LoadPreviousSession;
    public bool FilterIncludePreviousSessions;
    public bool CrossCharacterMessages;

    /// <summary>
    /// Global rules for messages that should not exist at all: a match is neither written to the
    /// message database nor shown in any tab. Same shape as the per-tab list on
    /// <see cref="Tab.MessageFilters"/>, but that one only hides. This one is irreversible - a
    /// message that was never stored cannot come back on the next refill.
    /// </summary>
    public List<MessageFilter> DatabaseMessageFilters = [];
    public bool SortAutoTranslate;

    // Off by default, and a missing key also reads as off: the per-frame timing behind it is only
    // worth its cost while someone is chasing a stutter.
    public bool SlowFrameDiagnostics;
    public bool CollapseDuplicateMessages;
    public bool CollapseKeepUniqueLinks;
    public bool PlaySounds = true;
    public bool KeepInputFocus = true;
    public bool InterceptKeybinds = true;
    public int MaxLinesToRender = 10_000; // 1-10000
    public bool Use24HourClock;

    // Off for new installs (emote images come from an outside CDN); a saved settings file keeps its own value.
    public bool ShowEmotes;
    public HashSet<string> BlockedEmotes = [];

    public bool FontsEnabled = true;
    public ExtraGlyphRanges ExtraGlyphRanges = 0;
    public float FontSizeV2 = 12.75f;
    public float SymbolsFontSizeV2 = 12.75f;
    public SingleFontSpec GlobalFontV2 = new()
    {
        // dalamud only ships KR as regular, which chat2 used previously for global fonts
        FontId = new DalamudAssetFontAndFamilyId(DalamudAsset.NotoSansKrRegular),
        SizePt = 12.75f,
    };
    public SingleFontSpec JapaneseFontV2 = new()
    {
        FontId = new DalamudAssetFontAndFamilyId(DalamudAsset.NotoSansJpMedium),
        SizePt = 12.75f,
    };
    public bool ItalicEnabled;
    public SingleFontSpec ItalicFontV2 = new()
    {
        FontId = new DalamudAssetFontAndFamilyId(DalamudAsset.NotoSansKrRegular),
        SizePt = 12.75f,
    };

    public float TooltipOffset;
    public float WindowAlpha = 100f;
    public Dictionary<ChatType, uint> ChatColours = new();
    // Contract for the live Plugin.Config: once loaded, this list is never edited in place - edits go
    // through EditTabs, which swaps in a changed copy. The message thread, refill tasks and web
    // requests enumerate it off the framework thread.
    public List<Tab> Tabs = [];

    public void EditTabs(Action<List<Tab>> edit)
    {
        var copy = new List<Tab>(Tabs);
        edit(copy);
        Tabs = copy;
    }

    // Running-max cache for ChatLog.DrawConditions()'s "hide when inactive" check: the max
    // LastActivity across tabs that are always eligible to keep the window shown
    // (!PopOut && UnhideOnActivity). Kept in sync incrementally from Tab.AddMessage and
    // recalculated wholesale wherever tab membership (PopOut/UnhideOnActivity/the Tabs list
    // itself) can change, so DrawConditions never has to re-scan Tabs every frame.
    [NonSerialized] public long MaxUnhideEligibleTabActivity;

    public void RecalculateMaxUnhideEligibleTabActivity()
    {
        var max = 0L;
        foreach (var tab in Tabs)
            if (!tab.PopOut && tab.UnhideOnActivity && tab.LastActivity > max)
                max = tab.LastActivity;

        MaxUnhideEligibleTabActivity = max;
    }

    public bool OverrideStyle;
    public string? ChosenStyle;

    public ConfigKeyBind? ChatTabForward;
    public ConfigKeyBind? ChatTabBackward;

    // Webinterface
    public bool WebinterfaceEnabled;
    public bool WebinterfaceAutoStart;
    public string WebinterfacePassword = WebinterfaceUtil.GenerateSimpleAuthCode();
    public int WebinterfacePort = 9000;
    // Contract for both: never changed in place after load. Web request threads add and test logins while the
    // framework thread saves (enumerates) the config, so every change swaps in a new collection.
    // WebSessions: WebinterfaceUtil.SessionKey -> expiry (Unix ms, UTC); the token itself is never stored.
    public Dictionary<string, long> WebSessions = new();
    // Plaintext tokens written by older versions; MigrateLegacyAuthTokens moves them into WebSessions.
    public HashSet<string> AuthStore = [];
    private static readonly object AuthStoreWriteLock = new();

    public void AddWebSession(string token, string password, long nowMs)
    {
        var key = WebinterfaceUtil.SessionKey(token, password);
        var expires = nowMs + (long) WebinterfaceUtil.SessionLifetime.TotalMilliseconds;
        lock (AuthStoreWriteLock)
            WebSessions = WebinterfaceUtil.AddSession(WebSessions, key, expires, nowMs);
    }

    public bool HasWebSession(string? token, long nowMs)
        => WebinterfaceUtil.IsSessionValid(WebSessions, token, WebinterfacePassword, nowMs);

    /// <summary>舊版明文權杖換成雜湊（各給一次完整效期）並清空明文；有搬才回 true（呼叫端要存檔）。</summary>
    public bool MigrateLegacyAuthTokens(long nowMs)
    {
        lock (AuthStoreWriteLock)
        {
            if (AuthStore.Count == 0)
                return false;

            var password = WebinterfacePassword;
            var sessions = WebSessions;
            if (WebinterfaceUtil.IsUsablePassword(password))
            {
                var expires = nowMs + (long) WebinterfaceUtil.SessionLifetime.TotalMilliseconds;
                foreach (var token in AuthStore)
                    sessions = WebinterfaceUtil.AddSession(sessions, WebinterfaceUtil.SessionKey(token, password), expires, nowMs);
            }

            WebSessions = sessions;
            AuthStore = [];
            return true;
        }
    }

    public void ClearAuthTokens()
    {
        lock (AuthStoreWriteLock)
        {
            WebSessions = new();
            AuthStore = [];
        }
    }
    public int WebinterfaceMaxLinesToSend = 1000; // 1-10000

    // Two-PC link. The key and the auto-tab flag are written by the link itself at runtime, so UpdateFrom
    // deliberately does not copy them: the settings window's snapshot would otherwise undo a fresh pairing.
    public bool LinkEnabled;
    public Link.LinkRole LinkRole = Link.LinkRole.Host;
    public string LinkPeerAddress = string.Empty;
    public int LinkPort = Link.ChatLink.DefaultPort;
    // Empty = listen on every interface and keep only private sources (the original behaviour).
    public string LinkBindAddress = string.Empty;
    public bool LinkShareChat = true;
    public bool LinkAllowRemoteSend;
    // Legacy plaintext copy only: the key now lives DPAPI-sealed in link-key.dat. Kept so an older
    // settings file still loads; ChatLink moves a value found here into that file and empties these.
    public string LinkKeyId = string.Empty;
    public string LinkKey = string.Empty;
    public bool LinkAutoTabDone;

    // Settings-window help texts shown expanded instead of behind info icons. The checkbox edits the live
    // config directly, so UpdateFrom deliberately does not copy it (saving the window's snapshot would undo it).
    public bool ShowAllDescriptions;

    // Migration safety
    public MigrationStatus MigrationStatus = MigrationStatus.NotStarted;

    public void UpdateFrom(Configuration other, bool backToOriginal)
    {
        if (backToOriginal)
            foreach (var tab in Tabs.Where(t => t.PopOut))
                tab.PopOut = false;

        HideChat = other.HideChat;
        HideDuringCutscenes = other.HideDuringCutscenes;
        HideWhenNotLoggedIn = other.HideWhenNotLoggedIn;
        HideWhenUiHidden = other.HideWhenUiHidden;
        HideInLoadingScreens = other.HideInLoadingScreens;
        HideInBattle = other.HideInBattle;
        HideWhenInactive = other.HideWhenInactive;
        InactivityHideTimeout = other.InactivityHideTimeout;
        InactivityHideActiveDuringBattle = other.InactivityHideActiveDuringBattle;
        InactivityHideChannelsV2 = other.InactivityHideChannelsV2.ToDictionary(pair => pair.Key, pair => pair.Value);
        InactivityHideExtraChatAll = other.InactivityHideExtraChatAll;
        InactivityHideExtraChatChannels = other.InactivityHideExtraChatChannels.ToHashSet();
        ShowHideButton = other.ShowHideButton;
        NativeItemTooltips = other.NativeItemTooltips;
        PrettierTimestamps = other.PrettierTimestamps;
        MoreCompactPretty = other.MoreCompactPretty;
        HideSameTimestamps = other.HideSameTimestamps;
        ShowNoviceNetwork = other.ShowNoviceNetwork;
        SidebarTabView = other.SidebarTabView;
        PrintChangelog = other.PrintChangelog;
        OnlyPreviewIf = other.OnlyPreviewIf;
        PreviewMinimum = other.PreviewMinimum;
        PreviewPosition = other.PreviewPosition;
        CommandHelpSide = other.CommandHelpSide;
        KeybindMode = other.KeybindMode;
        LanguageOverride = other.LanguageOverride;
        CanMove = other.CanMove;
        CanResize = other.CanResize;
        ShowTitleBar = other.ShowTitleBar;
        ShowPopOutTitleBar = other.ShowPopOutTitleBar;
        DatabaseBattleMessages = other.DatabaseBattleMessages;
        DatabaseGatherCraftMessages = other.DatabaseGatherCraftMessages;
        LoadPreviousSession = other.LoadPreviousSession;
        FilterIncludePreviousSessions = other.FilterIncludePreviousSessions;
        CrossCharacterMessages = other.CrossCharacterMessages;
        DatabaseMessageFilters = other.DatabaseMessageFilters.Select(f => f.Clone()).ToList();
        SortAutoTranslate = other.SortAutoTranslate;
        SlowFrameDiagnostics = other.SlowFrameDiagnostics;
        CollapseDuplicateMessages = other.CollapseDuplicateMessages;
        CollapseKeepUniqueLinks = other.CollapseKeepUniqueLinks;
        PlaySounds = other.PlaySounds;
        KeepInputFocus = other.KeepInputFocus;
        InterceptKeybinds = other.InterceptKeybinds;
        MaxLinesToRender = other.MaxLinesToRender;
        Use24HourClock = other.Use24HourClock;
        ShowEmotes = other.ShowEmotes;
        BlockedEmotes = other.BlockedEmotes.ToHashSet();
        FontsEnabled = other.FontsEnabled;
        ItalicEnabled = other.ItalicEnabled;
        ExtraGlyphRanges = other.ExtraGlyphRanges;
        FontSizeV2 = other.FontSizeV2;
        GlobalFontV2 = other.GlobalFontV2;
        JapaneseFontV2 = other.JapaneseFontV2;
        ItalicFontV2 = other.ItalicFontV2;
        SymbolsFontSizeV2 = other.SymbolsFontSizeV2;
        TooltipOffset = other.TooltipOffset;
        WindowAlpha = other.WindowAlpha;
        ChatColours = other.ChatColours.ToDictionary(entry => entry.Key, entry => entry.Value);
        var previousTabs = Tabs;
        Tabs = other.Tabs.Select(t => t.Clone()).ToList();
        if (backToOriginal)
            KeepPopOutLayout(previousTabs, Tabs);
        OverrideStyle = other.OverrideStyle;
        ChosenStyle = other.ChosenStyle;
        ChatTabForward = other.ChatTabForward;
        ChatTabBackward = other.ChatTabBackward;
        WebinterfaceEnabled = other.WebinterfaceEnabled;
        WebinterfaceAutoStart = other.WebinterfaceAutoStart;
        WebinterfacePassword = other.WebinterfacePassword;
        WebinterfacePort = other.WebinterfacePort;
        WebinterfaceMaxLinesToSend = other.WebinterfaceMaxLinesToSend;
        LinkEnabled = other.LinkEnabled;
        LinkRole = other.LinkRole;
        LinkPeerAddress = other.LinkPeerAddress;
        LinkPort = other.LinkPort;
        LinkBindAddress = other.LinkBindAddress;
        LinkShareChat = other.LinkShareChat;
        LinkAllowRemoteSend = other.LinkAllowRemoteSend;
        MigrationStatus = other.MigrationStatus;

        RecalculateMaxUnhideEligibleTabActivity();
    }

    // The settings window's copy of these fields dates from when it opened, while the pop-outs kept writing the live
    // ones; a save keeps the live values so windows do not jump back or regroup.
    private static void KeepPopOutLayout(List<Tab> live, List<Tab> saved)
    {
        foreach (var tab in saved)
        {
            foreach (var current in live)
            {
                if (current.Identifier != tab.Identifier)
                    continue;

                tab.PopOutGroup = current.PopOutGroup;
                tab.PopOutPos = current.PopOutPos;
                tab.PopOutSize = current.PopOutSize;
                break;
            }
        }
    }
}

[Serializable]
public enum UnreadMode
{
    All,
    Unseen,
    None,
}

public static class UnreadModeExt
{
    public static string Name(this UnreadMode mode) => mode switch
    {
        UnreadMode.All => Language.UnreadMode_All,
        UnreadMode.Unseen => Language.UnreadMode_Unseen,
        UnreadMode.None => Language.UnreadMode_None,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
    };

    public static string? Tooltip(this UnreadMode mode) => mode switch
    {
        UnreadMode.All => Language.UnreadMode_All_Tooltip,
        UnreadMode.Unseen => Language.UnreadMode_Unseen_Tooltip,
        UnreadMode.None => Language.UnreadMode_None_Tooltip,
        _ => null,
    };
}

[Serializable]
public class Tab
{
    public string Name = Language.Tab_DefaultName;

    [Obsolete("Removed in favor of SelectedChannels")]
    public Dictionary<ChatType, ChatSource> ChatCodes = new();

    public Dictionary<ChatType, (ChatSource, ChatSource)> SelectedChannels = new();
    public bool ExtraChatAll;
    public HashSet<Guid> ExtraChatChannels = [];

    /// <summary>
    /// Rules hiding messages from this tab by their text. Purely a view filter - the messages
    /// are still stored, so deleting a rule brings them back on the next refill. The global
    /// <see cref="Configuration.DatabaseMessageFilters"/> is the destructive counterpart.
    /// </summary>
    public List<MessageFilter> MessageFilters = [];

    public UnreadMode UnreadMode = UnreadMode.Unseen;
    public bool UnhideOnActivity;
    public bool DisplayTimestamp = true;
    public InputChannel? Channel;
    // false: Channel is only applied when the tab is switched to (or on login); the user may change it afterwards.
    public bool LockChannel = true;
    public bool PopOut;
    // Owned by the pop-out windows (Ui/Popout.cs), not the settings window. Tabs sharing a group reopen in one
    // window; Empty = a window of its own under the tab's name, as before groups existed. Kept when the tab goes
    // back to the main window, so popping it out again returns it to where it was.
    public Guid PopOutGroup;
    public Vector2? PopOutPos;
    // Unscaled (divided by the global scale), the unit Window.Size takes.
    public Vector2? PopOutSize;
    public bool IndependentOpacity;
    public float Opacity = 100f;
    public bool InputDisabled;
    public bool SupportsInput;

    public bool CanMove = true;
    public bool CanResize = true;

    public bool IndependentHide;
    public bool HideDuringCutscenes = true;
    public bool HideWhenNotLoggedIn = true;
    public bool HideWhenUiHidden = true;
    public bool HideInLoadingScreens;
    public bool HideInBattle;
    public bool HideWhenInactive;

    public bool IsTempTab;
    public bool AllSenderMessages;
    public TellTarget TellTarget = TellTarget.Empty();

    // Contract: such a tab holds only lines from the other computer (Message.FromOtherComputer), every
    // other tab only this computer's. Tab.Matches enforces it for every path that fills a tab.
    public bool FromOtherComputer;

    [NonSerialized] public uint Unread;
    [NonSerialized] public uint LastSendUnread;
    [NonSerialized] public long LastActivity;
    [NonSerialized] public MessageList Messages = new();

    [NonSerialized] public UsedChannel CurrentChannel = new();

    [NonSerialized] public Guid Identifier = Guid.NewGuid();

    public bool Matches(Message message)
    {
        if (message.FromOtherComputer != FromOtherComputer)
            return false;

        // Text rules run first so they also cover tell tabs, which take an early return below.
        if (MessageFilterSet.Blocks(MessageFilters, message))
            return false;

        // The other computer's lines carry no content ids, so the tell-target rules below cannot apply.
        if (FromOtherComputer)
            return message.Matches(SelectedChannels, ExtraChatAll, ExtraChatChannels);

        if (Channel == InputChannel.Tell && TellTarget.IsSet())
        {
            if (!message.Code.IsPlayerMessage())
                return false;

            if (TellTarget.ContentId == 0)
            {
                var target = TellTarget.Empty();
                foreach (var payload in new ReadOnlySeString(message.SenderSource.Encode()))
                {
                    if (target.FromCharacterLink(payload))
                        break; // Character link found
                }

                if (target.CompareNames(TellTarget))
                    TellTarget.ContentId = message.ContentId;
            }

            return message.MatchTellTarget(TellTarget, AllSenderMessages);
        }

        return message.Matches(SelectedChannels, ExtraChatAll, ExtraChatChannels);
    }

    public void AddMessage(Message message, bool unread = true)
    {
        Messages.AddPrune(message, MessageManager.MessageDisplayLimit);
        if (!unread)
            return;

        Unread += 1;
        if (message.Matches(Plugin.Config.InactivityHideChannelsV2, Plugin.Config.InactivityHideExtraChatAll, Plugin.Config.InactivityHideExtraChatChannels))
        {
            LastActivity = Environment.TickCount64;

            // Keep Configuration.MaxUnhideEligibleTabActivity's running max in sync instead of
            // ChatLog.DrawConditions() having to re-scan every tab each frame. Only tabs that
            // are unconditionally eligible (not popped out, UnhideOnActivity) feed this cache;
            // the current-tab special case is still checked live in DrawConditions since it's
            // an O(1) check.
            if (!PopOut && UnhideOnActivity && LastActivity > Plugin.Config.MaxUnhideEligibleTabActivity)
                Plugin.Config.MaxUnhideEligibleTabActivity = LastActivity;
        }
    }

    public void Clear()
        => Messages.Clear();

    public Tab Clone()
    {
        return new Tab
        {
            Name = Name,
            SelectedChannels = SelectedChannels.ToDictionary(pair => pair.Key, pair => pair.Value),
            ExtraChatAll = ExtraChatAll,
            ExtraChatChannels = ExtraChatChannels.ToHashSet(),
            MessageFilters = MessageFilters.Select(f => f.Clone()).ToList(),
            UnreadMode = UnreadMode,
            UnhideOnActivity = UnhideOnActivity,
            Unread = Unread,
            LastActivity = LastActivity,
            DisplayTimestamp = DisplayTimestamp,
            Channel = Channel,
            LockChannel = LockChannel,
            PopOut = PopOut,
            PopOutGroup = PopOutGroup,
            PopOutPos = PopOutPos,
            PopOutSize = PopOutSize,
            IndependentOpacity = IndependentOpacity,
            Opacity = Opacity,
            Identifier = Identifier,
            InputDisabled = InputDisabled,
            SupportsInput = SupportsInput,
            CurrentChannel = CurrentChannel.Clone(),
            CanMove = CanMove,
            CanResize = CanResize,
            IndependentHide = IndependentHide,
            HideDuringCutscenes = HideDuringCutscenes,
            HideWhenNotLoggedIn = HideWhenNotLoggedIn,
            HideWhenUiHidden = HideWhenUiHidden,
            HideInLoadingScreens = HideInLoadingScreens,
            HideInBattle = HideInBattle,
            HideWhenInactive = HideWhenInactive,
            IsTempTab = IsTempTab,
            AllSenderMessages = AllSenderMessages,
            TellTarget = TellTarget.Clone(),
            FromOtherComputer = FromOtherComputer,
        };
    }

    /// <summary>
    /// MessageList provides an ordered list of messages with duplicate ID
    /// tracking, sorting and mutex protection.
    /// </summary>
    public class MessageList
    {
        private readonly SemaphoreSlim LockSlim = new(1, 1);

        private readonly List<Message> Messages;
        private readonly HashSet<Guid> TrackedMessageIds;

        // Holds no state of its own (the lock and the list are this object's), so every reader gets the same one.
        private readonly RLockedMessageList ReadOnlyView;

        // What a login refill needs to know it may skip rows (MessageManager.RefillAfterLogin), under LockSlim:
        // ids dropped by the display limit since the last refill (null = too many to keep, refill everything),
        // and how many times anything else took messages out.
        private List<(Guid Id, long Date)>? PrunedSinceRefill = [];
        private long Removals;

        // Under LockSlim. Pruned counts messages dropped from the front by the display limit; Edits counts every
        // other change that is not an append at the end (sort, clear, removal). The draw loop keys its row cache on them.
        private long Pruned;
        private long Edits;

        public MessageList()
        {
            Messages = [];
            TrackedMessageIds = [];
            ReadOnlyView = new RLockedMessageList(LockSlim, Messages, this);
        }

        public MessageList(int initialCapacity)
        {
            Messages = new List<Message>(initialCapacity);
            TrackedMessageIds = new HashSet<Guid>(initialCapacity);
            ReadOnlyView = new RLockedMessageList(LockSlim, Messages, this);
        }

        public void AddPrune(Message message, int max)
        {
            LockSlim.Wait(-1);
            try
            {
                AddLocked(message);
                PruneMaxLocked(max);
            }
            finally
            {
                LockSlim.Release();
            }
        }

        public void AddSortPrune(IEnumerable<Message> messages, int max)
        {
            LockSlim.Wait(-1);
            try
            {
                foreach (var message in messages)
                    AddLocked(message);

                // Only a real reorder is an edit: when the list is already in date order (nothing added, or
                // everything added landed in order at the end) the draw loop sees a plain append.
                if (!IsSortedLocked())
                {
                    SortLocked();
                    Edits++;
                }

                PruneMaxLocked(max);
            }
            finally
            {
                LockSlim.Release();
            }
        }

        private void AddLocked(Message message)
        {
            if (TrackedMessageIds.Contains(message.Id))
                return;

            Messages.Add(message);
            TrackedMessageIds.Add(message.Id);
        }

        public void Clear()
        {
            LockSlim.Wait(-1);
            try
            {
                Messages.Clear();
                TrackedMessageIds.Clear();
                Removals++;
                Edits++;
            }
            finally
            {
                LockSlim.Release();
            }
        }

        /// <summary>
        /// Drops every message matching the predicate. Used when a channel is turned off for a
        /// tab so the messages already on screen go away immediately, instead of having to
        /// re-read the whole store. Must not be called while a TryGetReadOnly lock is held -
        /// LockSlim is not reentrant.
        /// </summary>
        public void RemoveWhere(Predicate<Message> predicate)
        {
            LockSlim.Wait(-1);
            try
            {
                for (var i = Messages.Count - 1; i >= 0; i--)
                {
                    if (!predicate(Messages[i]))
                        continue;

                    TrackedMessageIds.Remove(Messages[i].Id);
                    Messages.RemoveAt(i);
                    Removals++;
                    Edits++;
                }
            }
            finally
            {
                LockSlim.Release();
            }
        }

        // A linear scan: far cheaper than the sort it saves. The whole list is checked, so a list that
        // is out of order for any reason still gets sorted, as before.
        private bool IsSortedLocked()
        {
            for (var i = 1; i < Messages.Count; i++)
                if (Messages[i - 1].Date > Messages[i].Date)
                    return false;

            return true;
        }

        private void SortLocked()
        {
            Messages.Sort((a, b) => a.Date.CompareTo(b.Date));
        }

        private void PruneMaxLocked(int max)
        {
            while (Messages.Count > max)
            {
                var pruned = Messages[0];
                TrackedMessageIds.Remove(pruned.Id);
                Messages.RemoveAt(0);
                Pruned++;

                if (PrunedSinceRefill == null)
                    continue;
                if (PrunedSinceRefill.Count < MessageManager.MessageDisplayLimit)
                    PrunedSinceRefill.Add((pruned.Id, pruned.Date.ToUnixTimeMilliseconds()));
                else
                    PrunedSinceRefill = null;
            }
        }

        /// <summary>
        /// Starts a new refill period: hands back the ids pruned since the previous call (null when there were too
        /// many to keep) and the removal count, which only changes when something other than pruning took messages out.
        /// </summary>
        public List<(Guid Id, long Date)>? TakeRefillLog(out long removals)
        {
            LockSlim.Wait(-1);
            try
            {
                var pruned = PrunedSinceRefill;
                PrunedSinceRefill = [];
                removals = Removals;
                return pruned;
            }
            finally
            {
                LockSlim.Release();
            }
        }

        /// <summary>
        /// Returns an array copy of the message list for usage outside of main thread
        /// </summary>
        public async Task<Message[]> GetCopy(int millisecondsTimeout = -1)
        {
            // Releasing a lock this call never got would let two holders in and later overflow the semaphore.
            if (!await LockSlim.WaitAsync(millisecondsTimeout))
                throw new TimeoutException("Message list lock not acquired");

            try
            {
                return Messages.ToArray();
            }
            finally
            {
                LockSlim.Release();
            }
        }

        /// <summary>
        /// Returns a read-only list of messages while holding the lock, to be disposed exactly once
        /// (a using statement). Null when the lock was not acquired in time: nothing is held then,
        /// so there is nothing to dispose.
        /// </summary>
        public RLockedMessageList? TryGetReadOnly(int millisecondsTimeout)
        {
            return LockSlim.Wait(millisecondsTimeout) ? ReadOnlyView : null;
        }

        public class RLockedMessageList(SemaphoreSlim lockSlim, List<Message> messages, MessageList owner) : IReadOnlyList<Message>, IDisposable
        {
            public long Pruned => owner.Pruned;
            public long Edits => owner.Edits;

            public IEnumerator<Message> GetEnumerator()
            {
                return messages.GetEnumerator();
            }

            IEnumerator IEnumerable.GetEnumerator()
            {
                return GetEnumerator();
            }

            public int Count => messages.Count;

            public Message this[int index] => messages[index];

            public void Dispose()
            {
                lockSlim.Release();
            }
        }
    }
}

public class UsedChannel
{
    public InputChannel Channel = InputChannel.Invalid;
    public List<Chunk> Name = [];
    public TellTarget? TellTarget;

    public bool UseTempChannel;
    public InputChannel TempChannel = InputChannel.Invalid;
    public TellTarget? TempTellTarget;

    public void ResetTempChannel()
    {
        UseTempChannel = false;
        TempTellTarget = null;
        TempChannel = InputChannel.Invalid;
    }

    public void SetChannel(InputChannel channel)
    {
        Channel = channel;

        // Called every frame for a tab with a fixed channel. Name lists are never edited in place, so an empty one is
        // kept rather than replaced by another empty one.
        if (Name.Count > 0)
            Name = [];
    }

    public UsedChannel Clone()
    {
        return new UsedChannel
        {
            Channel = Channel,
            Name = Name,
            TellTarget = TellTarget?.Clone(),

            UseTempChannel = UseTempChannel,
            TempChannel = TempChannel,
            TempTellTarget = TempTellTarget?.Clone(),
        };
    }
}

[Serializable]
public enum PreviewPosition
{
    None,
    Inside,
    Top,
    Bottom,
    Tooltip,
}

public static class PreviewPositionExt
{
    public static string Name(this PreviewPosition position) => position switch
    {
        PreviewPosition.None => Language.Options_Preview_None,
        PreviewPosition.Inside => Language.Options_Preview_Inside,
        PreviewPosition.Top => Language.Options_Preview_Top,
        PreviewPosition.Bottom => Language.Options_Preview_Bottom,
        PreviewPosition.Tooltip => Language.Options_Preview_Tooltip,
        _ => throw new ArgumentOutOfRangeException(nameof(position), position, null),
    };
}

[Serializable]
public enum CommandHelpSide
{
    None,
    Left,
    Right,
}

public static class CommandHelpSideExt
{
    public static string Name(this CommandHelpSide side) => side switch
    {
        CommandHelpSide.None => Language.CommandHelpSide_None,
        CommandHelpSide.Left => Language.CommandHelpSide_Left,
        CommandHelpSide.Right => Language.CommandHelpSide_Right,
        _ => throw new ArgumentOutOfRangeException(nameof(side), side, null),
    };
}

[Serializable]
public enum KeybindMode
{
    Flexible,
    Strict,
}

public static class KeybindModeExt
{
    public static string Name(this KeybindMode mode) => mode switch
    {
        KeybindMode.Flexible => Language.KeybindMode_Flexible_Name,
        KeybindMode.Strict => Language.KeybindMode_Strict_Name,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
    };

    public static string? Tooltip(this KeybindMode mode) => mode switch
    {
        KeybindMode.Flexible => Language.KeybindMode_Flexible_Tooltip,
        KeybindMode.Strict => Language.KeybindMode_Strict_Tooltip,
        _ => null,
    };
}

[Serializable]
public enum LanguageOverride
{
    None,
    ChineseSimplified,
    ChineseTraditional,
    Dutch,
    English,
    French,
    German,
    Greek,

    // Italian,
    Japanese,

    // Korean,
    // Norwegian,
    PortugueseBrazil,
    Romanian,
    Russian,
    Spanish,
    Swedish,
}

public static class LanguageOverrideExt
{
    public static string Name(this LanguageOverride mode) => mode switch
    {
        LanguageOverride.None => Language.LanguageOverride_None,
        LanguageOverride.ChineseSimplified => "简体中文",
        LanguageOverride.ChineseTraditional => "繁體中文",
        LanguageOverride.Dutch => "Nederlands",
        LanguageOverride.English => "English",
        LanguageOverride.French => "Français",
        LanguageOverride.German => "Deutsch",
        LanguageOverride.Greek => "Ελληνικά",
        // LanguageOverride.Italian => "Italiano",
        LanguageOverride.Japanese => "日本語",
        // LanguageOverride.Korean => "한국어 (Korean)",
        // LanguageOverride.Norwegian => "Norsk",
        LanguageOverride.PortugueseBrazil => "Português do Brasil",
        LanguageOverride.Romanian => "Română",
        LanguageOverride.Russian => "Русский",
        LanguageOverride.Spanish => "Español",
        LanguageOverride.Swedish => "Svenska",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
    };

    public static string Code(this LanguageOverride mode) => mode switch
    {
        LanguageOverride.None => "",
        LanguageOverride.ChineseSimplified => "zh-hans",
        LanguageOverride.ChineseTraditional => "zh-hant",
        LanguageOverride.Dutch => "nl",
        LanguageOverride.English => "en",
        LanguageOverride.French => "fr",
        LanguageOverride.German => "de",
        LanguageOverride.Greek => "el",
        // LanguageOverride.Italian => "it",
        LanguageOverride.Japanese => "ja",
        // LanguageOverride.Korean => "ko",
        // LanguageOverride.Norwegian => "no",
        LanguageOverride.PortugueseBrazil => "pt-br",
        LanguageOverride.Romanian => "ro",
        LanguageOverride.Russian => "ru",
        LanguageOverride.Spanish => "es",
        LanguageOverride.Swedish => "sv",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
    };
}

[Serializable]
[Flags]
public enum ExtraGlyphRanges
{
    ChineseFull = 1 << 0,
    ChineseSimplifiedCommon = 1 << 1,
    Cyrillic = 1 << 2,
    Japanese = 1 << 3,
    Korean = 1 << 4,
    Thai = 1 << 5,
    Vietnamese = 1 << 6,
}

public static class ExtraGlyphRangesExt
{
    public static string Name(this ExtraGlyphRanges ranges) => ranges switch
    {
        ExtraGlyphRanges.ChineseFull => Language.ExtraGlyphRanges_ChineseFull_Name,
        ExtraGlyphRanges.ChineseSimplifiedCommon => Language.ExtraGlyphRanges_ChineseSimplifiedCommon_Name,
        ExtraGlyphRanges.Cyrillic => Language.ExtraGlyphRanges_Cyrillic_Name,
        ExtraGlyphRanges.Japanese => Language.ExtraGlyphRanges_Japanese_Name,
        ExtraGlyphRanges.Korean => Language.ExtraGlyphRanges_Korean_Name,
        ExtraGlyphRanges.Thai => Language.ExtraGlyphRanges_Thai_Name,
        ExtraGlyphRanges.Vietnamese => Language.ExtraGlyphRanges_Vietnamese_Name,
        _ => throw new ArgumentOutOfRangeException(nameof(ranges), ranges, null),
    };

    public static unsafe nint Range(this ExtraGlyphRanges ranges) => ranges switch
    {
        ExtraGlyphRanges.ChineseFull => (nint)ImGui.GetIO().Fonts.GetGlyphRangesChineseFull(),
        ExtraGlyphRanges.ChineseSimplifiedCommon => (nint)ImGui.GetIO().Fonts.GetGlyphRangesChineseSimplifiedCommon(),
        ExtraGlyphRanges.Cyrillic => (nint)ImGui.GetIO().Fonts.GetGlyphRangesCyrillic(),
        ExtraGlyphRanges.Japanese => (nint)ImGui.GetIO().Fonts.GetGlyphRangesJapanese(),
        ExtraGlyphRanges.Korean => (nint)ImGui.GetIO().Fonts.GetGlyphRangesKorean(),
        ExtraGlyphRanges.Thai => (nint)ImGui.GetIO().Fonts.GetGlyphRangesThai(),
        ExtraGlyphRanges.Vietnamese => (nint)ImGui.GetIO().Fonts.GetGlyphRangesVietnamese(),
        _ => throw new ArgumentOutOfRangeException(nameof(ranges), ranges, null),
    };
}
