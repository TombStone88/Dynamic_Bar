using System;
using DynamicIsland.App.Services;
using Windows.Media;
using Xunit;

namespace DynamicIsland.Tests
{
    public class MediaDetectionTests
    {
        [Theory]
        [InlineData("Spotify.exe", true)]
        [InlineData("SpotifyAB.SpotifyMusic_zpdnekdrzrea0", true)]
        [InlineData("AppleInc.AppleMusicWin_nzyj5cx40ttqa", true)]
        [InlineData("TIDAL.exe", true)]
        [InlineData("AmazonMusic.exe", true)]
        [InlineData("Deezer.exe", true)]
        [InlineData("YouTubeMusic.exe", true)]
        [InlineData("ytmdesktop.exe", true)]
        [InlineData("musicbee.exe", true)]
        [InlineData("foobar2000.exe", true)]
        [InlineData("aimp.exe", true)]
        [InlineData("itunes.exe", true)]
        [InlineData("winamp.exe", true)]
        [InlineData("Microsoft.Media.Player", true)]
        [InlineData("Microsoft.ZuneMusic_8wekyb3d8bbwe", true)]
        [InlineData("MSEdge", true)]
        [InlineData("msedge.exe", true)]
        [InlineData("Microsoft.MicrosoftEdge_8wekyb3d8bbwe", true)]
        [InlineData("chrome.exe", true)]
        [InlineData("Google.Chrome", true)]
        [InlineData("brave.exe", true)]
        [InlineData("firefox.exe", true)]
        [InlineData("opera.exe", true)]
        [InlineData("vlc.exe", true)]
        [InlineData("VideoLAN.VLC_p3a1bgm23j0g4", true)]
        [InlineData("potplayer.exe", false)]
        [InlineData("netflix.exe", false)]
        [InlineData("primevideo.exe", false)]
        [InlineData("disneyplus.exe", false)]
        [InlineData("hulu.exe", false)]
        public void AppId_Classification_FiltersMediaProperly(string appId, bool expectedSupported)
        {
            bool result = MediaManager.IsSupportedMusicApp(appId);
            Assert.Equal(expectedSupported, result);
        }

        [Theory]
        // 1. Spotify & Dedicated desktop music players
        [InlineData("Spotify.exe", MediaPlaybackType.Music, "Blinding Lights", "The Weeknd", "After Hours", true)]
        [InlineData("Spotify.exe", null, "Starboy", "The Weeknd", "Starboy", true)]
        [InlineData("AppleInc.AppleMusicWin_nzyj5cx40ttqa", MediaPlaybackType.Music, "Anti-Hero", "Taylor Swift", "Midnights", true)]
        [InlineData("TIDAL.exe", MediaPlaybackType.Music, "Easy On Me", "Adele", "30", true)]
        [InlineData("AmazonMusic.exe", MediaPlaybackType.Music, "Flowers", "Miley Cyrus", "Endless Summer Vacation", true)]
        [InlineData("Deezer.exe", MediaPlaybackType.Music, "Save Your Tears", "The Weeknd", "After Hours", true)]
        [InlineData("musicbee.exe", null, "Time", "Pink Floyd", "The Dark Side of the Moon", true)]
        [InlineData("foobar2000.exe", null, "Stairway to Heaven", "Led Zeppelin", "Led Zeppelin IV", true)]

        // 2. Normal YouTube on youtube.com (Microsoft Edge & Chrome)
        // Actual live Edge GSMTC session observed:
        [InlineData("MSEdge", MediaPlaybackType.Music, "The Neighbourhood - Softcore (Lyrics)", "7clouds Rock", "", true)]
        // Edge with "- YouTube" tab suffix:
        [InlineData("MSEdge", MediaPlaybackType.Music, "The Neighbourhood - Softcore (Lyrics) - YouTube", "7clouds Rock", "", true)]
        // YouTube with PlaybackType.Unknown:
        [InlineData("msedge.exe", MediaPlaybackType.Unknown, "The Neighbourhood - Softcore (Lyrics)", "7clouds Rock", "", true)]
        // YouTube music video with PlaybackType.Video:
        [InlineData("msedge.exe", MediaPlaybackType.Video, "Dua Lipa - Levitating (Official Music Video)", "Dua Lipa", "", true)]
        // Chrome with music video and "- YouTube" suffix:
        [InlineData("chrome.exe", MediaPlaybackType.Video, "Queen – Bohemian Rhapsody (Official Video Remastered) - YouTube", "Queen Official", "", true)]
        // Standard "Artist - Track" title without YouTube Music branding:
        [InlineData("chrome.exe", MediaPlaybackType.Unknown, "Coldplay - Yellow - YouTube", "Coldplay", "", true)]
        [InlineData("msedge.exe", MediaPlaybackType.Unknown, "Taylor Swift - Cruel Summer (Official Audio)", "Taylor Swift", "", true)]
        [InlineData("chrome.exe", MediaPlaybackType.Unknown, "Imagine Dragons - Believer (Lyric Video)", "ImagineDragons", "", true)]
        [InlineData("msedge.exe", MediaPlaybackType.Video, "chill lofi beats to relax/study to", "Lofi Girl", "", true)]
        [InlineData("chrome.exe", MediaPlaybackType.Video, "Alan Walker - Fade [NCS Release]", "NoCopyrightSounds", "", true)]
        [InlineData("chrome.exe", MediaPlaybackType.Video, "Post Malone, Swae Lee - Sunflower", "Post Malone", "", true)]

        // 3. YouTube Music (PWA and web service)
        [InlineData("msedge.exe", MediaPlaybackType.Music, "Levitating", "Dua Lipa", "Future Nostalgia", true)]
        [InlineData("msedge.exe", MediaPlaybackType.Unknown, "Starboy", "The Weeknd", "Starboy", true)]
        [InlineData("msedge.exe", MediaPlaybackType.Unknown, "Shape of You - YouTube Music", "Ed Sheeran", "", true)]
        [InlineData("msedge.exe", MediaPlaybackType.Unknown, "Something in the Orange", "Zach Bryan - Topic", "", true)]
        [InlineData("MSEdge.cinhimbnkkaeohfgghhklpknlkffjgod", MediaPlaybackType.Unknown, "Peaches", "Justin Bieber", "Justice", true)]
        [InlineData("chrome.exe", MediaPlaybackType.Music, "Levitating", "Dua Lipa", "Future Nostalgia", true)]
        [InlineData("chrome.exe", MediaPlaybackType.Unknown, "Starboy", "The Weeknd", "Starboy", true)]
        [InlineData("chrome.exe", MediaPlaybackType.Unknown, "Blinding Lights - YouTube Music", "The Weeknd", "", true)]
        [InlineData("chrome.exe", MediaPlaybackType.Unknown, "Fast Car", "Luke Combs • Topic", "", true)]
        [InlineData("chrome-cinhimbnkkaeohfgghhklpknlkffjgod-Default", MediaPlaybackType.Unknown, "Stay", "The Kid LAROI", "F*CK LOVE 3", true)]

        // 4. Other web music services (SoundCloud, Bandcamp, Spotify Web, etc.)
        [InlineData("chrome.exe", MediaPlaybackType.Unknown, "Midnight City", "M83", "SoundCloud", true)]
        [InlineData("msedge.exe", MediaPlaybackType.Unknown, "Chill Beats", "Lofi Girl", "Bandcamp", true)]
        [InlineData("chrome.exe", MediaPlaybackType.Unknown, "Circles", "Post Malone", "Spotify", true)]
        [InlineData("msedge.exe", MediaPlaybackType.Unknown, "Vampire", "Olivia Rodrigo", "Apple Music", true)]
        [InlineData("chrome.exe", MediaPlaybackType.Music, "Web Radio Track", "Web DJ", "", true)]

        // 5. Ordinary Movies, Tutorials, Gaming, News, and Browser Videos (Must be Ignored)
        [InlineData("msedge.exe", MediaPlaybackType.Video, "Avengers: Endgame Official Trailer", "Marvel Entertainment", "", false)]
        [InlineData("chrome.exe", MediaPlaybackType.Video, "How Quantum Computers Work", "Veritasium", "", false)]
        [InlineData("chrome.exe", MediaPlaybackType.Unknown, "How to Code in C# - Full Course - YouTube", "ProgrammingChannel", "", false)]
        [InlineData("msedge.exe", MediaPlaybackType.Unknown, "Minecraft Hardcore Episode 100 - YouTube", "GamerChannel", "", false)]
        [InlineData("msedge.exe", MediaPlaybackType.Video, "Stranger Things S04E01", "", "", false)]
        [InlineData("chrome.exe", MediaPlaybackType.Unknown, "Squid Game | Netflix", "", "", false)]
        [InlineData("msedge.exe", MediaPlaybackType.Unknown, "The Boys S03E01 | Prime Video", "", "", false)]
        [InlineData("chrome.exe", MediaPlaybackType.Video, "Twitch Rivals Tournament", "TwitchRivals", "", false)]
        [InlineData("chrome.exe", MediaPlaybackType.Unknown, "Inception Full Movie (Official Video)", "MovieClip", "", false)]
        [InlineData("msedge.exe", MediaPlaybackType.Video, "iPhone 16 Pro Review: One Month Later! - YouTube", "MKBHD", "", false)]
        [InlineData("chrome.exe", MediaPlaybackType.Video, "Real Madrid vs Barcelona 3-2 Match Highlights - YouTube", "LaLiga", "", false)]

        // 6. VLC movie playback (Must be Ignored) vs VLC music playback (Supported)
        [InlineData("vlc.exe", MediaPlaybackType.Video, "Inception.2010.1080p.mkv", "", "", false)]
        [InlineData("vlc.exe", MediaPlaybackType.Unknown, "Dune.Part.Two.2024.2160p.BluRay.x265.mkv", "", "", false)]
        [InlineData("vlc.exe", MediaPlaybackType.Unknown, "Gladiator.2000.720p.web-dl.mp4", "", "", false)]
        [InlineData("vlc.exe", MediaPlaybackType.Music, "Bohemian Rhapsody", "Queen", "A Night at the Opera", true)]
        [InlineData("vlc.exe", MediaPlaybackType.Unknown, "01 - Bohemian Rhapsody.flac", "Queen", "A Night at the Opera", true)]
        [InlineData("vlc.exe", MediaPlaybackType.Unknown, "Track01.mp3", "Queen", "", true)]

        // 7. Dedicated video players (Must be Ignored)
        [InlineData("potplayer.exe", MediaPlaybackType.Video, "Movie.mp4", "", "", false)]
        [InlineData("netflix.exe", MediaPlaybackType.Video, "The Crown S01E01", "", "", false)]
        [InlineData("primevideo.exe", MediaPlaybackType.Video, "Reacher S02E01", "", "", false)]
        public void MusicDetection_DistinguishesMusicFromVideo(
            string appId,
            MediaPlaybackType? playbackType,
            string title,
            string artist,
            string albumTitle,
            bool expectedMusic)
        {
            bool result = MediaManager.IsMusicSession(appId, playbackType, title, artist, albumTitle);
            Assert.Equal(expectedMusic, result);
        }
    }
}
