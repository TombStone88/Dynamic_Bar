namespace DynamicIsland.App.Models
{
    /// <summary>
    /// Represents all possible states of the Dynamic Island.
    /// </summary>
    public enum IslandState
    {
        /// <summary>Clock + Weather pill (168×36, r=18)</summary>
        Resting,

        /// <summary>Calendar deck (360×180, r=28)</summary>
        CalendarDeck,

        /// <summary>Compact music pill (270×38, r=19)</summary>
        CompactMusic,

        /// <summary>Expanded music deck (360×180, r=28)</summary>
        ExpandedMusic,

        /// <summary>Voice companion deck (350×70, r=28)</summary>
        VoiceCompanion,

        /// <summary>Gaming telemetry chip (290×34, r=17)</summary>
        GamingTelemetry,

        /// <summary>Temporary volume HUD (224×38, r=19)</summary>
        VolumeHud,

        /// <summary>LocalSend file transfer deck (360×140, r=28)</summary>
        FileTransfer,

        /// <summary>Active countdown timer & reminder view (196×40, r=20)</summary>
        TimerDeck
    }

    /// <summary>
    /// Stores the target dimensions and corner radius for a given state.
    /// </summary>
    public record IslandDimensions(double Width, double Height, double CornerRadius)
    {
        public static IslandDimensions ForState(IslandState state) => state switch
        {
            IslandState.Resting => new(168, 36, 18),
            IslandState.CalendarDeck => new(360, 180, 28),
            IslandState.CompactMusic => new(270, 38, 19),
            IslandState.ExpandedMusic => new(360, 180, 28),
            IslandState.VoiceCompanion => new(200, 42, 21),
            IslandState.GamingTelemetry => new(290, 34, 17),
            IslandState.VolumeHud => new(224, 38, 19),
            IslandState.FileTransfer => new(360, 140, 28),
            IslandState.TimerDeck => new(196, 40, 20),
            _ => new(168, 36, 18)
        };
    }
}
