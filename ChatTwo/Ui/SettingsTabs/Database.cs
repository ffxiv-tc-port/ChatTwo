using System.Diagnostics;
using ChatTwo.Code;
using ChatTwo.Resources;
using ChatTwo.Util;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Text;

namespace ChatTwo.Ui.SettingsTabs;

public sealed class Database : ISettingsTab
{
    private Plugin Plugin { get; }
    private Configuration Mutable { get; }

    public string Name => Language.Options_Database_Tab + "###tabs-database";

    public Database(Plugin plugin, Configuration mutable)
    {
        Plugin = plugin;
        Mutable = mutable;
    }

    private bool ShowAdvanced;

    private long DatabaseLastRefreshTicks;
    private long DatabaseSize;
    private long DatabaseLogSize;

    // COUNT(*) takes tens of ms on a large database, so it runs on the thread pool on a connection of its own.
    // -1 until the first count lands; one count at a time, and a refresh waits until the running one is done.
    private long DatabaseMessageCount = -1;
    private int CountRunning;
    private bool CountFailureLogged;

    private FileInfo? OldDb;
    private FileInfo? MigratedOldDb;
    private long OldDbCheckedTicks;

    public void Draw(bool changed)
    {
        if (changed)
            ShowAdvanced = ImGui.GetIO().KeyShift;

        ImGuiUtil.OptionCheckbox(ref Mutable.DatabaseBattleMessages, Language.Options_DatabaseBattleMessages_Name, Language.Options_DatabaseBattleMessages_Description);
        ImGuiUtil.OptionCheckbox(ref Mutable.DatabaseGatherCraftMessages, Language.Options_DatabaseGatherCraftMessages_Name, Language.Options_DatabaseGatherCraftMessages_Description);
        ImGui.Spacing();

        if (ImGuiUtil.OptionCheckbox(ref Mutable.LoadPreviousSession, Language.Options_LoadPreviousSession_Name, Language.Options_LoadPreviousSession_Description))
            if (Mutable.LoadPreviousSession)
                Mutable.FilterIncludePreviousSessions = true;

        ImGui.Spacing();

        if (ImGuiUtil.OptionCheckbox(ref Mutable.FilterIncludePreviousSessions, Language.Options_FilterIncludePreviousSessions_Name, Language.Options_FilterIncludePreviousSessions_Description))
            if (!Mutable.FilterIncludePreviousSessions)
                Mutable.LoadPreviousSession = false;

        ImGui.Spacing();

        // Saving the settings window always runs ClearAllTabs + FilterAllTabsAsync, so both
        // directions of this toggle are applied correctly without any extra handling here:
        // turning it on back-fills the other characters, turning it off drops them again.
        ImGuiUtil.OptionCheckbox(ref Mutable.CrossCharacterMessages, Language.Options_CrossCharacterMessages_Name, Language.Options_CrossCharacterMessages_Description);

        ImGui.Spacing();

        ImGuiUtil.MessageFilterEditor("db-filters", Language.Options_MessageFilters_Database_Name, Language.Options_MessageFilters_Database_Description, Mutable.DatabaseMessageFilters, Language.Options_MessageFilters_Database_Warning);

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // Looked up every 5 seconds rather than every frame; FileInfo caches the answer in between.
        var now = Environment.TickCount64;
        if (OldDb == null || MigratedOldDb == null || now - OldDbCheckedTicks >= 5000)
        {
            OldDb = new FileInfo(Path.Join(Plugin.Interface.ConfigDirectory.FullName, "chat.db"));
            MigratedOldDb = new FileInfo(Path.Join(Plugin.Interface.ConfigDirectory.FullName, "chat-litedb.db"));
            OldDbCheckedTicks = now;
        }

        var old = OldDb;
        var migratedOld = MigratedOldDb;
        if (old.Exists || migratedOld.Exists)
        {
            ImGui.TextUnformatted(Language.Options_Database_Old_Heading);
            ImGui.Spacing();

            if (ImGuiUtil.CtrlShiftButton(Language.Options_Database_Old_Delete, Language.Options_Database_Old_Delete_Tooltip))
            {
                try
                {
                    if (old.Exists)
                        old.Delete();
                    else
                        migratedOld.Delete();
                    WrapperUtil.AddNotification(Language.Options_Database_Old_Delete_Success, NotificationType.Success);
                }
                catch (Exception e)
                {
                    Plugin.Log.Error(e, "Unable to delete old database");
                    WrapperUtil.AddNotification(Language.Options_Database_Old_Delete_Error, NotificationType.Error);
                }
            }

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();
        }

        if (ImGui.Button(Language.DbViewer_Open))
            Plugin.DbViewer.IsOpen = true;

        if (ImGui.IsItemHovered())
            ImGuiUtil.Tooltip(Language.DbViewer_Open_Tooltip);

        ImGui.Spacing();

        ImGui.TextUnformatted(Language.Options_Database_Metadata_Heading);
        using (ImRaii.PushIndent(ImGui.GetStyle().IndentSpacing, false))
        {
            // Refresh the database size and message count every 5 seconds to avoid
            // constant stat calls and spamming the database.
            if (DatabaseLastRefreshTicks + 5 * 1000 < Environment.TickCount64 && Volatile.Read(ref CountRunning) == 0)
            {
                DatabaseSize = Plugin.MessageManager.Store.DatabaseSize();
                DatabaseLogSize = Plugin.MessageManager.Store.DatabaseLogSize();
                StartMessageCount();
                DatabaseLastRefreshTicks = Environment.TickCount64;
            }

            // Copy the directory path instead of the file path so people can
            // paste it into their file explorer.
            ImGuiUtil.NoteText(string.Format(Language.Options_Database_Metadata_Path, MessageManager.DatabasePath()));
            if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
            {
                var path = Path.GetDirectoryName(MessageManager.DatabasePath());
                ImGui.SetClipboardText(path);
                WrapperUtil.AddNotification(Language.Options_Database_Metadata_CopyConfigPathNotification, NotificationType.Info);
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                ImGuiUtil.Tooltip(Language.Options_Database_Metadata_CopyConfigPath);
            }

            ImGuiUtil.NoteText(string.Format(Language.Options_Database_Metadata_Size, StringUtil.BytesToString(DatabaseSize)));
            if (ImGui.IsItemHovered())
                ImGuiUtil.Tooltip(StringUtil.BytesToString(DatabaseSize));

            ImGuiUtil.NoteText(string.Format(Language.Options_Database_Metadata_LogSize, StringUtil.BytesToString(DatabaseLogSize)));
            if (ImGui.IsItemHovered())
                ImGuiUtil.Tooltip(StringUtil.BytesToString(DatabaseLogSize));

            var messageCount = Interlocked.Read(ref DatabaseMessageCount);
            ImGuiUtil.NoteText(string.Format(Language.Options_Database_Metadata_MessageCount, messageCount < 0 ? "?" : (object) messageCount));

            if (ImGuiUtil.CtrlShiftButton(Language.Options_ClearDatabase_Button, Language.Options_ClearDatabase_Tooltip))
            {
                Plugin.Log.Warning("Clearing messages from database");
                Plugin.MessageManager.Store.ClearMessages();
                Plugin.MessageManager.ClearAllTabs();

                // Refresh on next draw
                DatabaseLastRefreshTicks = 0;
                WrapperUtil.AddNotification(Language.Options_ClearDatabase_Success, NotificationType.Info);
            }
        }

        ImGui.Spacing();

        if (!ShowAdvanced)
            return;

        using var treeNode = ImRaii.TreeNode(Language.Options_Database_Advanced);
        using var wrap = ImRaii.TextWrapPos(0.0f);

        ImGuiUtil.WarningText(Language.Options_Database_Advanced_Warning);
        if (ImGuiUtil.CtrlShiftButton("Perform maintenance", "Ctrl+Shift: MessageManager.Store.PerformMaintenance()"))
            Plugin.MessageManager.Store.PerformMaintenance();

        if (ImGuiUtil.CtrlShiftButton("Reload messages from database", "Ctrl+Shift: MessageManager.FilterAllTabs()"))
        {
            Plugin.MessageManager.ClearAllTabs();
            Plugin.MessageManager.FilterAllTabsAsync();
        }

        if (ImGuiUtil.CtrlShiftButton("Inject 10,000 messages", "Ctrl+Shift: creates 10,000 unique messages (async)"))
        {
            // Player state is read here, on the framework thread; the worker only gets the copies.
            var playerName = Plugin.PlayerState.CharacterName;
            var worldId = Plugin.PlayerState.HomeWorld.ValueNullable?.RowId ?? 0;
            new Thread(() => InsertMessagesGuarded(10_000, playerName, worldId)).Start();
        }
        ImGui.Spacing();
    }

    // Draw thread only; the caller has checked CountRunning.
    private void StartMessageCount()
    {
        Volatile.Write(ref CountRunning, 1);
        var store = Plugin.MessageManager.Store;
        Task.Run(() =>
        {
            try
            {
                using var conn = store.OpenReadOnlyConnection();
                Interlocked.Exchange(ref DatabaseMessageCount, MessageStore.MessageCount(conn));
            }
            catch (Exception ex)
            {
                // The last count stays on screen; logged once so a locked database does not repeat every 5 seconds.
                if (!CountFailureLogged)
                {
                    CountFailureLogged = true;
                    Plugin.Log.Warning(ex, "Unable to count the stored messages");
                }
            }
            finally
            {
                Volatile.Write(ref CountRunning, 0);
            }
        });
    }

    // An exception escaping a thread we created ends the game process, so the whole body is caught.
    private void InsertMessagesGuarded(int count, string playerName, uint worldId)
    {
        try
        {
            InsertMessages(count, playerName, worldId);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Injecting test messages failed");
        }
    }

    private void InsertMessages(int count, string playerName, uint worldId)
    {
        Plugin.Log.Info($"Inserting {count} messages due to user request");

        // Generate
        var stopwatch = Stopwatch.StartNew();
        var senderSource = new SeStringBuilder()
            .AddText("<")
            .Add(new PlayerPayload(playerName, worldId))
            .AddText("Random Message")
            .Add(RawPayload.LinkTerminator)
            .AddText(">: ")
            .Build();
        var senderChunks = ChunkUtil.ToChunks(senderSource, ChunkSource.Sender, ChatType.Debug).ToList();
        var messages = new List<Message>(count);
        for (var i = 0; i < count; i++)
        {
            var contentSource = new SeStringBuilder()
                .AddText("Random message payload - ")
                .AddItalics(Guid.NewGuid().ToString())
                .Build();
            var contentChunks = ChunkUtil.ToChunks(contentSource, ChunkSource.Content, ChatType.Debug).ToList();

            var chatCode = new ChatCode(XivChatType.Say, 0, 0);
            messages.Add(new Message(
                Guid.NewGuid(),
                Plugin.MessageManager.CurrentContentId,
                Plugin.MessageManager.CurrentContentId,
                DateTimeOffset.UtcNow,
                chatCode,
                senderChunks,
                contentChunks,
                senderSource,
                contentSource,
                Guid.Empty
            ));
        }

        var elapsedTicks = stopwatch.ElapsedTicks;
        stopwatch.Stop();
        Plugin.Log.Info($"Crafted {count} messages in {elapsedTicks} ticks ({elapsedTicks / TimeSpan.TicksPerMillisecond}ms)");

        // Insert
        stopwatch = Stopwatch.StartNew();
        foreach (var message in messages)
            Plugin.MessageManager.Store.UpsertMessage(message);

        elapsedTicks = stopwatch.ElapsedTicks;
        stopwatch.Stop();
        Plugin.Log.Info($"Upserted {count} messages in {elapsedTicks} ticks ({elapsedTicks / TimeSpan.TicksPerMillisecond}ms)");

        // Clear tabs during framework frame
        Plugin.Framework.Run(() =>
        {
            stopwatch = Stopwatch.StartNew();
            Plugin.MessageManager.ClearAllTabs();
            elapsedTicks = stopwatch.ElapsedTicks;
            stopwatch.Stop();
            Plugin.Log.Info($"Cleared {Plugin.Config.Tabs.Count} tabs in {elapsedTicks} ticks ({elapsedTicks / TimeSpan.TicksPerMillisecond}ms)");
        }).Wait();

        // Fetch and filter during framework frame
        Plugin.Framework.Run(() =>
        {
            stopwatch = Stopwatch.StartNew();
            // Intentionally synchronous
            Plugin.MessageManager.FilterAllTabs();
            elapsedTicks = stopwatch.ElapsedTicks;
            stopwatch.Stop();
            Plugin.Log.Info($"Fetched and filtered all tabs in {elapsedTicks} ticks ({elapsedTicks / TimeSpan.TicksPerMillisecond}ms)");
        }).Wait();
    }
}
