using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using ChatTwo.Http;
using ChatTwo.Ipc;
using ChatTwo.Resources;
using ChatTwo.Ui;
using ChatTwo.Ui.ChatLog;
using ChatTwo.Util;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;

namespace ChatTwo;

// ReSharper disable once ClassNeverInstantiated.Global
public sealed class Plugin : IDalamudPlugin
{
    public const string PluginName = "Chat 2";

    [PluginService] public static IPluginLog Log { get; private set; } = null!;
    [PluginService] public static IDalamudPluginInterface Interface { get; private set; } = null!;
    [PluginService] public static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] public static IClientState ClientState { get; private set; } = null!;
    [PluginService] public static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] public static ICondition Condition { get; private set; } = null!;
    [PluginService] public static IDataManager DataManager { get; private set; } = null!;
    [PluginService] public static IFramework Framework { get; private set; } = null!;
    [PluginService] public static IGameGui GameGui { get; private set; } = null!;
    [PluginService] public static IKeyState KeyState { get; private set; } = null!;
    [PluginService] public static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] public static IPlayerState DalamudPlayerState { get; private set; } = null!;
    [PluginService] public static IPartyList PartyList { get; private set; } = null!;
    [PluginService] public static ITargetManager TargetManager { get; private set; } = null!;
    [PluginService] public static ITextureProvider TextureProvider { get; private set; } = null!;
    [PluginService] public static IGameInteropProvider GameInteropProvider { get; private set; } = null!;
    [PluginService] public static IGameConfig GameConfig { get; private set; } = null!;
    [PluginService] public static INotificationManager Notification { get; private set; } = null!;
    [PluginService] public static IAddonLifecycle AddonLifecycle { get; private set; } = null!;
    [PluginService] public static ISeStringEvaluator Evaluator { get; private set; } = null!;

    // TC note：本 repo 釘的 Dalamud **有** Dalamud.Plugin.Services.IPlayerState ——
    // 上面的 DalamudPlayerState 就是它的 [PluginService] 注入。PlayerStateCompat 轉發的是
    // Plugin.DalamudPlayerState（ContentId）與 Plugin.ObjectTable（其餘）；
    // 這層 wrapper 留著只是為了維持 Plugin.PlayerState.* 這個既有呼叫形狀，不動全 repo 的呼叫點。
    public static Util.PlayerStateCompatAccessor PlayerState { get; } = new();

    public static Configuration Config = null!;
    public static FileDialogManager FileDialogManager { get; private set; } = null!;

    public readonly WindowSystem WindowSystem = new(PluginName);
    public SettingsWindow SettingsWindow { get; }
    public ChatLog ChatLog { get; }
    public DbViewer DbViewer { get; }
    public InputPreview InputPreview { get; }
    public CommandHelpWindow CommandHelpWindow { get; }
    public SeStringDebugger SeStringDebugger { get; }
    public DebuggerWindow DebuggerWindow { get; }

    public Commands Commands { get; }
    public GameFunctions.GameFunctions Functions { get; }
    public MessageManager MessageManager { get; }
    public IpcManager Ipc { get; }
    public ExtraChat ExtraChat { get; }
    public TypingIpc TypingIpc { get; }
    public FontManager FontManager { get; }

    public readonly ServerCore ServerCore;

    // Null until the constructor gets to it; the message thread and refills may already be running.
    internal Link.ChatLink? ChatLink { get; private set; }

    public int DeferredSaveFrames = -1;

    // Turning a channel back on for a tab needs a re-filter to back-fill the messages that were
    // previously excluded, but that hits SQLite on a shared connection. Coalesce bursts of
    // toggles into a single run instead of firing one per click.
    public int DeferredFilterFrames = -1;

    public DateTime GameStarted { get; }

    public Vector4 DefaultText = Vector4.Zero;

    // Tab management needs to happen outside the chatlog window class for access reasons
    public int LastTab { get; set; }
    public int? WantedTab { get; set; }
    public Tab CurrentTab
    {
        get
        {
            var i = LastTab;
            var tabs = Config.Tabs;
            return i > -1 && i < tabs.Count ? tabs[i] : new Tab();
        }
    }

    public Plugin()
    {
        try
        {
            GameStarted = Process.GetCurrentProcess().StartTime.ToUniversalTime();

            Config = Interface.GetPluginConfig() as Configuration ?? new Configuration();

#pragma warning disable CS0618 // Type or member is obsolete
            // TODO Remove after 01.07.2026
            // Migrate old channel values
            if (Config.Version <= 5)
            {
                foreach (var tab in Config.Tabs)
                {
                    if (tab.ChatCodes.Count > 0)
                    {
                        tab.SelectedChannels = tab.ChatCodes.ToDictionary(pair => pair.Key, pair => (pair.Value, pair.Value));
                        tab.ChatCodes.Clear();
                    }

                    if (Config.InactivityHideChannels.Count > 0)
                    {
                        Config.InactivityHideChannelsV2 = Config.InactivityHideChannels.ToDictionary(pair => pair.Key, pair => (pair.Value, pair.Value));
                        Config.InactivityHideChannels.Clear();
                    }

                    Config.Version = 6;
                    SaveConfig();
                }
            }
#pragma warning restore CS0618 // Type or member is obsolete

            if (Config.Tabs.Count == 0)
                Config.Tabs.Add(TabsUtil.VanillaGeneral);

            LanguageChanged(Interface.UiLanguage);
            ImGuiUtil.Initialize(this);

            FileDialogManager = new FileDialogManager();

            // This is called by followup functions if the player is already logged in
            ServerCore = new ServerCore(this);
            ServerCore.EnsureUsablePassword(notify: Config.WebinterfaceEnabled);

            Commands = new Commands();
            Functions = new GameFunctions.GameFunctions(this);
            Ipc = new IpcManager();
            TypingIpc = new TypingIpc(this);
            ExtraChat = new ExtraChat();
            FontManager = new FontManager();

            MessageManager = new MessageManager(this); // Does it require UI?

            ChatLog = new ChatLog(this);
            SettingsWindow = new SettingsWindow(this);
            DbViewer = new DbViewer(this);
            InputPreview = new InputPreview(ChatLog.InputHandler);
            CommandHelpWindow = new CommandHelpWindow(ChatLog);
            SeStringDebugger = new SeStringDebugger(this);
            DebuggerWindow = new DebuggerWindow(this);

            WindowSystem.AddWindow(ChatLog);
            WindowSystem.AddWindow(SettingsWindow);
            WindowSystem.AddWindow(DbViewer);
            WindowSystem.AddWindow(InputPreview);
            WindowSystem.AddWindow(CommandHelpWindow);
            WindowSystem.AddWindow(SeStringDebugger);
            WindowSystem.AddWindow(DebuggerWindow);

            ChatLink = new Link.ChatLink(this);

            FontManager.BuildFonts();

            Interface.UiBuilder.DisableCutsceneUiHide = true;
            Interface.UiBuilder.DisableGposeUiHide = true;

            // let all the other components register, then initialize commands
            Commands.Initialise();

            if (Interface.Reason is not PluginLoadReason.Boot)
                MessageManager.FilterAllTabsAsync();

            // Last on purpose: the game hooks' detours read Functions, ChatLog and ServerCore.
            Functions.Chat.Start();

            Framework.Update += FrameworkUpdate;
            Interface.UiBuilder.Draw += Draw;
            Interface.LanguageChanged += LanguageChanged;

            if (Config.ShowEmotes)
                Task.Run(EmoteCache.LoadData);

            #if !DEBUG
            // Avoid 300ms hitch when sending first message by preloading the
            // auto-translate cache. Don't do this in debug because it makes
            // profiling difficult.
            AutoTranslate.PreloadCache();
            #endif

            // Automatically start the webserver if requested
            if (Config is { WebinterfaceEnabled: true, WebinterfaceAutoStart: true })
            {
                Task.Run(() =>
                {
                    if (ServerCore.Start())
                        ServerCore.Run();
                });
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Plugin load threw an error, turning off plugin");
            Dispose();

            // Re-throw the exception to fail the plugin load.
            throw;
        }
    }

    // Suppressing this warning because Dispose() is called in Plugin() if the
    // load fails, so some values may not be initialized.
    [SuppressMessage("ReSharper", "ConditionalAccessQualifierIsNonNullableAccordingToAPIContract")]
    public void Dispose()
    {
        Interface.LanguageChanged -= LanguageChanged;
        Interface.UiBuilder.Draw -= Draw;
        Framework.Update -= FrameworkUpdate;

        // A deferred save that has not come due yet would otherwise be lost with the unload.
        if (DeferredSaveFrames >= 0 && Config != null)
            SaveConfig();

        // IPC 註銷／退訂放在會碰原生或視窗的步驟之前：那些步驟擲例外時，留在 CallGate 上的委派會釘住整個舊版本。
        TypingIpc?.Dispose();
        ExtraChat?.Dispose();
        Ipc?.Dispose();

        // Bounded (LinkTiming.DisposeWait per side): closing the sockets must not hang the game.
        ChatLink?.Dispose();

        GameFunctions.GameFunctions.SetChatInteractable(true);

        WindowSystem?.RemoveAllWindows();
        ChatLog?.Dispose();
        DbViewer?.Dispose();
        InputPreview?.Dispose();
        SettingsWindow?.Dispose();
        DebuggerWindow?.Dispose();
        SeStringDebugger?.Dispose();

        Functions?.Dispose();
        Commands?.Dispose();

        EmoteCache.Dispose();
        FontManager?.MarkUnloaded();

        // These two are independent subsystems (SQLite message store vs. web server host), so
        // run their (each internally-bounded) async teardown in parallel instead of back-to-back
        // to avoid stacking their worst-case wait times on the calling thread during unload.
        Task.WaitAll(
        [
            MessageManager?.DisposeAsync().AsTask() ?? Task.CompletedTask,
            ServerCore?.DisposeAsync().AsTask() ?? Task.CompletedTask,
        ]);
    }

    private void Draw()
    {
        ChatLog.BeginFrame();

        if (Config.HideInLoadingScreens && Condition[ConditionFlag.BetweenAreas])
        {
            ChatLog.FinalizeFrame();
            UpdateTypingIpcGuarded();
            ChatLog.EndFrameDiag();
            return;
        }

        ChatLog.IsHidden = HideStateHelper.HideStateCheck(ChatLog, Config.HideInBattle, Config.HideDuringCutscenes, Config.HideWhenNotLoggedIn, ChatLog.InputHandler.Activate);

        Interface.UiBuilder.DisableUserUiHide = !Config.HideWhenUiHidden;
        DefaultText = ImGui.GetStyle().Colors[(int)ImGuiCol.Text];

        using ((Config.FontsEnabled ? FontManager.RegularFont : FontManager.Axis).Push())
            WindowSystem.Draw();

        ChatLog.FinalizeFrame();
        UpdateTypingIpcGuarded();

        try
        {
            FileDialogManager.Draw();
        }
        catch (Exception ex)
        {
            LogDrawFailureOnce(ref FileDialogFailureLogged, ex, "Error drawing the file dialog");
        }

        ChatLog.EndFrameDiag();
    }

    // An exception escaping this Draw handler makes Dalamud drop it for the session, which leaves
    // no Chat 2 window while the native chat log stays hidden. The tail steps therefore contain
    // their own failures; logging once is enough because a failing step fails every frame.
    private bool TypingIpcFailureLogged;
    private bool FileDialogFailureLogged;

    private void UpdateTypingIpcGuarded()
    {
        try
        {
            TypingIpc.Update();
        }
        catch (Exception ex)
        {
            LogDrawFailureOnce(ref TypingIpcFailureLogged, ex, "Error updating the chat input state IPC");
        }
    }

    private static void LogDrawFailureOnce(ref bool logged, Exception ex, string message)
    {
        if (logged)
            return;

        logged = true;
        Log.Error(ex, $"{message} (further failures of this step are not logged this session)");
    }

    public void SaveConfig()
    {
        Interface.SavePluginConfig(Config);
    }

    public void LanguageChanged(string langCode)
    {
        var info = Config.LanguageOverride is LanguageOverride.None
            ? new CultureInfo(MapDalamudLanguage(langCode))
            : new CultureInfo(Config.LanguageOverride.Code());

        Language.Culture = info;
    }

    // TC Dalamud reports UiLanguage "tw", which CultureInfo resolves to the
    // Twi (Ghana) language, silently falling back to English resources; map
    // Chinese-flavoured codes onto the shipped zh satellites instead.
    private static string MapDalamudLanguage(string langCode) => langCode switch
    {
        "tw" or "zh-TW" or "zh-Hant" => "zh-Hant",
        "zh" or "zh-CN" or "zh-Hans" => "zh-Hans",
        _ => langCode,
    };

    private static readonly string[] ChatAddonNames =
    [
        "ChatLog",
        "ChatLogPanel_0",
        "ChatLogPanel_1",
        "ChatLogPanel_2",
        "ChatLogPanel_3",
    ];

    private void FrameworkUpdate(IFramework framework)
    {
        try
        {
            OnUpdate();
        }
        catch (Exception ex)
        {
            UpdateGuard.Report(nameof(Plugin), ex);
        }
    }

    private void OnUpdate()
    {
        ChatLink?.Pump();

        if (DeferredSaveFrames >= 0 && DeferredSaveFrames-- == 0)
            SaveConfig();

        if (DeferredFilterFrames >= 0 && DeferredFilterFrames-- == 0)
            MessageManager.FilterAllTabsAsync();

        if (!Config.HideChat)
            return;

        // Tabs with input disabled intentionally fall back to the native chat log (see
        // Chat.ChatLogRefreshDetour's early-return for InputDisabled tabs) so the player still has a way
        // to type. "Interactable" here is really the addon's IsVisible flag, so if it was hidden on a
        // previous frame it needs to be actively restored, or the native box stays invisible while still
        // silently capturing/sending keystrokes.
        var wantInteractable = CurrentTab.InputDisabled;
        foreach (var name in ChatAddonNames)
            if (GameFunctions.GameFunctions.IsAddonInteractable(name) != wantInteractable)
                GameFunctions.GameFunctions.SetAddonInteractable(name, wantInteractable);
    }

    public static bool InBattle => Condition[ConditionFlag.InCombat];
    public static bool GposeActive => Condition[ConditionFlag.WatchingCutscene];
    public static bool CutsceneActive => Condition[ConditionFlag.OccupiedInCutSceneEvent] || Condition[ConditionFlag.WatchingCutscene78];
}
