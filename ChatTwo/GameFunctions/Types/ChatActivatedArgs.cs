namespace ChatTwo.GameFunctions.Types;

public sealed class ChatActivatedArgs
{
    public string? AddIfNotPresent { get; init; }
    public string? Input { get; init; }
    public ChannelSwitchInfo ChannelSwitchInfo { get; }
    public TellReason? TellReason { get; init; }
    public TellTarget? TellTarget { get; init; }
    public bool TellSpecial { get; init; } //  specific to Eureka/Bozja/Zadnor
    // False for the web interface: set the channel without opening the game's chat input or playing its sound.
    public bool FocusInput { get; init; } = true;

    public ChatActivatedArgs(ChannelSwitchInfo channelSwitchInfo)
    {
        ChannelSwitchInfo = channelSwitchInfo;
    }
}
