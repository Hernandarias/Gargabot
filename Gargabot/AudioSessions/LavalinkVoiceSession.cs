using DSharpPlus.CommandsNext;
using Gargabot.Utils.LavalinkUtilities;
using Gargabot.Utils.SpotifyUtils;

namespace Gargabot.AudioSessions
{
    public class LavalinkVoiceSession : VoiceSession
    {
        private LinkedList<NewLavalinkTrack> queue;
        private bool radioMode;
        private NewLavalinkTrack ? lastTrackPlayed;
        private Dictionary<string, bool> ?currentRadioHistory;
        private bool artistRadioMode;
        private string ?artistRadioArtistId;
        private string ?radioSeedVideoId;

        public LavalinkVoiceSession()
        {
            queue = new LinkedList<NewLavalinkTrack>();
            IsPaused = false;
            Joined = false;
            IsSkipped = false;
            IsPlayingJoinAudio = false;
            RadioMode = false;
            artistRadioMode = false;
            CallerTextChannelId = 0;

        }

        public int Volume { get; set; } = 100;
        public LinkedList<NewLavalinkTrack> Queue { get => queue; }
        public bool RadioMode { get => radioMode; set => radioMode = value; }
        public NewLavalinkTrack ?LastTrackPlayed { get => lastTrackPlayed; set => lastTrackPlayed = value; }
        public Dictionary<string, bool> ?CurrentRadioHistory { get => currentRadioHistory; set => currentRadioHistory = value; }
        public bool ArtistRadioMode { get => artistRadioMode; set => artistRadioMode = value; }
        public string ?ArtistRadioArtistId { get => artistRadioArtistId; set => artistRadioArtistId = value; }
        public string ?RadioSeedVideoId { get => radioSeedVideoId; set => radioSeedVideoId = value; }
        public bool IsStartingPlayback { get; set; }

        public CommandContext? RadioSelectionCommandContext { get; set; }

        // Artist Radio pool and playback state
        public List<SpotifyTrack> ArtistRadioTrackPool { get; set; } = new();
        public List<SpotifyTrack> PlayedArtistTracks { get; set; } = new();
        public HashSet<string> ExistingArtistTrackTitles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public bool LoadingMoreArtistTracks { get; set; } = false;

        public bool PlaybackFailed { get; set; }
        public int PlaybackRetries { get; set; }
        public TimeSpan ResumePosition { get; set; }

        // Prefetch state
        public NewLavalinkTrack? PrefetchedNextTrack { get; set; }
        public Task? PrefetchTask { get; set; }
        public CancellationTokenSource? PrefetchCts { get; set; }
    }
}
