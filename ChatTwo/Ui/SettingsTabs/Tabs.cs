using ChatTwo.Code;
using ChatTwo.Resources;
using ChatTwo.Util;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Interface.Colors;

namespace ChatTwo.Ui.SettingsTabs;

public sealed class Tabs : ISettingsTab
{
    private readonly Plugin Plugin;
    private Configuration Mutable { get; }

    public string Name => Language.Options_Tabs_Tab + "###tabs-tabs";

    private int ToOpen = -2;

    public Tabs(Plugin plugin, Configuration mutable)
    {
        Plugin = plugin;
        Mutable = mutable;
    }

    public void Draw(bool changed)
    {
        const string addTabPopup = "add-tab-popup";

        if (ImGuiUtil.IconButton(FontAwesomeIcon.Plus, tooltip: Language.Options_Tabs_Add))
            ImGui.OpenPopup(addTabPopup);

        using (var popup = ImRaii.Popup(addTabPopup))
        {
            if (popup)
            {
                if (ImGui.Selectable(Language.Options_Tabs_NewTab))
                    Mutable.Tabs.Add(new Tab());

                ImGui.Separator();

                if (ImGui.Selectable(string.Format(Language.Options_Tabs_Preset, Language.Tabs_Presets_General)))
                    Mutable.Tabs.Add(TabsUtil.VanillaGeneral);

                if (ImGui.Selectable(string.Format(Language.Options_Tabs_Preset, Language.Tabs_Presets_Event)))
                    Mutable.Tabs.Add(TabsUtil.VanillaEvent);

                if (ImGui.Selectable(string.Format(Language.Options_Tabs_Preset, Language.Tabs_Presets_Tell)))
                    Mutable.Tabs.Add(TabsUtil.VanillaTellExclusive);
            }
        }

        var toRemove = -1;
        var doOpens = ToOpen > -2;
        for (var i = 0; i < Mutable.Tabs.Count; i++)
        {
            var tab = Mutable.Tabs[i];

            if (doOpens)
                ImGui.SetNextItemOpen(i == ToOpen);

            using var treeNode = ImRaii.TreeNode($"{tab.Name}###tab-{i}");
            if (!treeNode.Success)
                continue;

            using var pushedId = ImRaii.PushId($"tab-{i}");

            // Same rule as the chat window's tab menu: the last tab stays.
            if (ImGuiUtil.IconButton(FontAwesomeIcon.TrashAlt, tooltip: Language.Options_Tabs_Delete) && Mutable.Tabs.Count > 1)
            {
                toRemove = i;
                ToOpen = -1;
            }

            ImGui.SameLine();

            if (ImGuiUtil.IconButton(FontAwesomeIcon.ArrowUp, tooltip: Language.Options_Tabs_MoveUp) && i > 0)
            {
                (Mutable.Tabs[i - 1], Mutable.Tabs[i]) = (Mutable.Tabs[i], Mutable.Tabs[i - 1]);
                ToOpen = i - 1;
            }

            ImGui.SameLine();

            if (ImGuiUtil.IconButton(FontAwesomeIcon.ArrowDown, tooltip: Language.Options_Tabs_MoveDown) && i < Mutable.Tabs.Count - 1)
            {
                (Mutable.Tabs[i + 1], Mutable.Tabs[i]) = (Mutable.Tabs[i], Mutable.Tabs[i + 1]);
                ToOpen = i + 1;
            }

            ImGui.InputText(Language.Options_Tabs_Name, ref tab.Name, 512, ImGuiInputTextFlags.EnterReturnsTrue);
            ImGuiUtil.OptionCheckbox(ref tab.FromOtherComputer, Language.Options_Tabs_FromOtherComputer, Language.Options_Tabs_FromOtherComputer_Help);
            ImGui.Checkbox(Language.Options_Tabs_ShowTimestamps, ref tab.DisplayTimestamp);
            ImGui.Checkbox(Language.Options_Tabs_PopOut, ref tab.PopOut);
            if (tab.PopOut)
            {
                using var _ = ImRaii.PushIndent(10.0f);
                ImGui.Checkbox(Language.Options_Tabs_SupportInput, ref tab.SupportsInput);

                ImGui.Checkbox(Language.Options_Tabs_IndependentOpacity, ref tab.IndependentOpacity);
                if (tab.IndependentOpacity)
                    ImGuiUtil.DragFloatVertical(Language.Options_Tabs_Opacity, ref tab.Opacity, 0.25f, 0f, 100f, $"{tab.Opacity:N2}%%", ImGuiSliderFlags.AlwaysClamp);

                ImGui.Checkbox(Language.Options_Tabs_IndependentHide, ref tab.IndependentHide);
                if (tab.IndependentHide)
                {
                    using var __ = ImRaii.PushIndent(10.0f);
                    ImGuiUtil.OptionCheckbox(ref tab.HideDuringCutscenes, Language.Options_HideDuringCutscenes_Name);
                    ImGui.Spacing();

                    ImGuiUtil.OptionCheckbox(ref tab.HideWhenNotLoggedIn, Language.Options_HideWhenNotLoggedIn_Name);
                    ImGui.Spacing();

                    ImGuiUtil.OptionCheckbox(ref tab.HideWhenUiHidden, Language.Options_HideWhenUiHidden_Name);
                    ImGui.Spacing();

                    ImGuiUtil.OptionCheckbox(ref tab.HideInLoadingScreens, Language.Options_HideInLoadingScreens_Name);
                    ImGui.Spacing();

                    ImGuiUtil.OptionCheckbox(ref tab.HideInBattle, Language.Options_HideInBattle_Name);
                    ImGui.Spacing();
                }

                ImGuiUtil.OptionCheckbox(ref tab.CanMove, Language.Popout_CanMove_Name);
                ImGui.Spacing();

                ImGuiUtil.OptionCheckbox(ref tab.CanResize, Language.Popout_CanResize_Name);
                ImGui.Spacing();
            }

            using (var combo = ImGuiUtil.BeginComboVertical(Language.Options_Tabs_UnreadMode, tab.UnreadMode.Name()))
            {
                if (combo.Success)
                {
                    foreach (var mode in Enum.GetValues<UnreadMode>())
                    {
                        if (ImGui.Selectable(mode.Name(), tab.UnreadMode == mode))
                            tab.UnreadMode = mode;

                        if (mode.Tooltip() is { } tooltip && ImGui.IsItemHovered())
                            ImGuiUtil.Tooltip(tooltip);
                    }
                }
            }

            if (Mutable.HideWhenInactive)
                ImGui.Checkbox(Language.Options_Tabs_InactivityBehaviour, ref tab.UnhideOnActivity);

            ImGui.Checkbox(Language.Options_Tabs_NoInput, ref tab.InputDisabled);
            // The other computer's tab picks its channel in the tab itself (it never sets this game's channel).
            if (!tab.InputDisabled && !tab.FromOtherComputer)
            {
                var input = tab.Channel?.ToChatType().Name() ?? Language.Options_Tabs_NoInputChannel;
                using (var combo = ImGuiUtil.BeginComboVertical(Language.Options_Tabs_InputChannel, input))
                {
                    if (combo.Success)
                    {
                        if (ImGui.Selectable(Language.Options_Tabs_NoInputChannel, tab.Channel == null))
                            tab.Channel = null;

                        foreach (var channel in Enum.GetValues<InputChannel>())
                            if (ImGui.Selectable(channel.ToChatType().Name(), tab.Channel == channel))
                                tab.Channel = channel;
                    }
                }

                if (tab.Channel is not null)
                {
                    ImGui.Checkbox(Language.Options_Tabs_LockChannel, ref tab.LockChannel);
                    ImGuiUtil.HelpText(Language.Options_Tabs_LockChannel_Help);
                }

                // TC note：本 repo 釘的 Dalamud **有** IObjectTable.LocalPlayer
                // （宣告在 Dalamud/Plugin/Services/IObjectTable.cs），下一行用的就是它。
                var player = Plugin.ObjectTable.LocalPlayer;
                if (tab.Channel == InputChannel.Tell && player != null)
                {
                    ImGui.Checkbox(Language.Options_Tabs_SenderMessages, ref tab.AllSenderMessages);
                    ImGuiUtil.HelpText(Language.Options_Help_SenderMessagesV2);

                    var (worlds, worldNames) = Sheets.SortedWorldsOnDatacenter(player);

                    using (ImRaii.ItemWidth(ImGui.GetWindowWidth() / 3f))
                    {
                        ImGui.Text(Language.Options_Header_Target);
                        ImGui.SameLine();

                        var name = tab.TellTarget.Name;
                        if (ImGui.InputText("##targetInput", ref name, 21))
                            tab.TellTarget.Name = name;

                        ImGui.SameLine();

                        // TC note: worlds 有可能是空集合(查詢異常、資料來源缺漏等),
                        // 空集合上直接索引 worlds[0] 或呼叫 .First() 會丟例外,
                        // 而這段程式碼在密語分頁被畫的時候每幀都會執行,一旦丟例外就是每幀當機。
                        if (worlds.Count == 0)
                        {
                            using var _ = ImRaii.Disabled();
                            using var combo = ImRaii.Combo("###player-world", Language.Options_Tabs_NoWorldsAvailable);
                        }
                        else
                        {
                            var selectedWorld = 0;
                            for (var w = 0; w < worlds.Count; w++)
                            {
                                if (worlds[w].RowId == tab.TellTarget.World)
                                {
                                    selectedWorld = w;
                                    break;
                                }
                            }

                            using (var combo = ImRaii.Combo("###player-world", worldNames[selectedWorld]))
                            {
                                if (combo.Success)
                                {
                                    var lastDc = worlds.First().DataCenter.RowId;
                                    foreach (var (idx, world) in worlds.Index())
                                    {
                                        if (lastDc != world.DataCenter.RowId)
                                        {
                                            lastDc = world.DataCenter.RowId;
                                            ImGui.Separator();
                                        }

                                        if (ImGui.Selectable(worldNames[idx], selectedWorld == idx))
                                        {
                                            selectedWorld = idx;
                                            tab.TellTarget.World = worlds[selectedWorld].RowId;
                                        }
                                    }
                                }
                            }
                        }
                    }

                    if (tab.TellTarget.ContentId == 0)
                        ImGuiUtil.WrappedTextWithColor(ImGuiColors.DalamudOrange, Language.Options_Tabs_ContentIdWarning);

                    var target = (Plugin.TargetManager.SoftTarget ?? Plugin.TargetManager.Target) as IPlayerCharacter;
                    using (ImRaii.Disabled(target == null))
                    {
                        if (ImGui.Button(Language.Options_Tab_SetTarget) && target != null)
                            tab.TellTarget.FromTarget(target);
                    }
                }
            }

            ImGuiUtil.MessageFilterEditor("tab-filters", Language.Options_MessageFilters_Tab_Name, Language.Options_MessageFilters_Tab_Description, tab.MessageFilters);

            using var disabled = ImRaii.Disabled(tab.Channel == InputChannel.Tell);
            ImGuiUtil.ChannelSelector(Language.Options_Tabs_Channels, tab.SelectedChannels);
            if (tab.Channel == InputChannel.Tell && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            {
                // 還在上面的 ImRaii.Disabled 區段內，不把 Alpha 推回 1 說明框會跟著變淡。
                using var tooltipAlpha = ImRaii.PushStyle(ImGuiStyleVar.Alpha, 1f);
                ImGui.SetTooltip(Language.Options_Tabs_TellTabChannelSelection);
            }

            ImGuiUtil.ExtraChatSelector(Language.Options_Tabs_ExtraChatChannels, ref tab.ExtraChatAll, tab.ExtraChatChannels);
            if (tab.Channel == InputChannel.Tell && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            {
                using var tooltipAlpha = ImRaii.PushStyle(ImGuiStyleVar.Alpha, 1f);
                ImGui.SetTooltip(Language.Options_Tabs_TellTabChannelSelection);
            }
        }

        if (toRemove > -1)
        {
            Mutable.Tabs.RemoveAt(toRemove);
            Plugin.WantedTab = 0;
        }

        if (doOpens)
            ToOpen = -2;
    }
}
