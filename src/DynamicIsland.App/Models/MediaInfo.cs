namespace DynamicIsland.App.Models
{
    /// <summary>
    /// Holds metadata about the currently playing media track.
    /// </summary>
    public class MediaInfo
    {
        public string Title { get; set; } = string.Empty;
        public string Artist { get; set; } = string.Empty;
        public string AlbumTitle { get; set; } = string.Empty;
        public System.Windows.Media.Imaging.BitmapImage? AlbumArt { get; set; }
        public System.TimeSpan Position { get; set; }
        public System.TimeSpan Duration { get; set; }
        public bool IsPlaying { get; set; }
        public string SourceApp { get; set; } = string.Empty;
    }
}
