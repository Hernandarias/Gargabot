using Gargabot.AudioSessions;
using Gargabot.Parameters;
using Gargabot.Utils.DeezerUtils;
using Gargabot.Utils.Spotify;
using Gargabot.Utils.SpotifyUtils;
using Gargabot.Utils.Youtube;
using Lavalink4NET;
using Lavalink4NET.Rest.Entities.Tracks;
using Lavalink4NET.Tracks;

namespace Gargabot.Utils.LavalinkUtilities
{
    public static class LavalinkController
    {
        public static async Task<Tuple<string, string>> getArtistIdAndTrackFromName(string name)
        {
            SpotifyController sutils = new SpotifyController(BotParameters.LoadFromJson(BotParameters.GetAppSettingsPath()).spotifyCredentials!);
            return await sutils.GetArtistIdAndTrackFromArtistName(name);
        }

        public static async Task<NewLavalinkTrack?> getNextRadioTrack(IAudioService audioService, string videoId, Dictionary<string, bool> history)
        {
            string url = await YoutubeMusicController.GetRecommendationFromVideoId(videoId, history);
            if (string.IsNullOrWhiteSpace(url)) return null;

            YoutubeVideo ytVideo = await YoutubeController.getVideoInfo(url);
            if (ytVideo is null || string.IsNullOrWhiteSpace(ytVideo.Url) || string.IsNullOrWhiteSpace(ytVideo.Id)) return null;

            NewLavalinkTrack nlt = new NewLavalinkTrack(ytVideo.Title, ytVideo.Url, ytVideo.Thumbnail, ytVideo.Duration);
            nlt.YoutubeVideoId = ytVideo.Id;

            return nlt;
        }

        public static async Task<NewLavalinkTrack?> getNextArtistRadioTrack(IAudioService audioService, string videoId, string artistId, Dictionary<string, bool> history)
        {
            string url = await YoutubeMusicController.GetRecommendationFromVideoIdAndSpotifyArtistId(videoId, artistId, history);
            if (string.IsNullOrWhiteSpace(url)) return null;

            YoutubeVideo ytVideo = await YoutubeController.getVideoInfo(url);
            if (ytVideo is null || string.IsNullOrWhiteSpace(ytVideo.Url) || string.IsNullOrWhiteSpace(ytVideo.Id)) return null;

            NewLavalinkTrack nlt = new NewLavalinkTrack(ytVideo.Title, ytVideo.Url, ytVideo.Thumbnail, ytVideo.Duration);
            nlt.YoutubeVideoId = ytVideo.Id;

            return nlt;
        }

        public static async Task<NewLavalinkTrack?> getNextArtistRadioTrackFromPool(IAudioService audioService, LavalinkVoiceSession session)
        {
            var botParams = BotParameters.LoadFromJson(BotParameters.GetAppSettingsPath());

            while (true)
            {
                SpotifyTrack? spotifyTrack = null;

                lock (session.ArtistRadioTrackPool)
                {
                    if (session.ArtistRadioTrackPool.Count == 0 && session.PlayedArtistTracks.Count > 0)
                    {
                        int skipRecent = Math.Min(15, session.PlayedArtistTracks.Count / 2);
                        var candidates = session.PlayedArtistTracks.Take(Math.Max(1, session.PlayedArtistTracks.Count - skipRecent)).ToList();

                        Random rng = new Random();
                        int n = candidates.Count;
                        while (n > 1)
                        {
                            n--;
                            int k = rng.Next(n + 1);
                            (candidates[k], candidates[n]) = (candidates[n], candidates[k]);
                        }

                        session.ArtistRadioTrackPool.AddRange(candidates);
                    }

                    if (session.ArtistRadioTrackPool.Count > 0)
                    {
                        spotifyTrack = session.ArtistRadioTrackPool[0];
                        session.ArtistRadioTrackPool.RemoveAt(0);
                        session.PlayedArtistTracks.Add(spotifyTrack);
                    }
                }

                if (spotifyTrack is null)
                    break;

                string query = !string.IsNullOrEmpty(spotifyTrack.FullTitle)
                    ? spotifyTrack.FullTitle.Replace("¡]", " ")
                    : spotifyTrack.Title;

                // Build clean "Song Artist" query without album suffix for better YTM ATV hits
                string ytmQuery = query;
                if (!string.IsNullOrEmpty(spotifyTrack.FullTitle) && spotifyTrack.FullTitle.Contains("¡]"))
                {
                    var parts = spotifyTrack.FullTitle.Split("¡]");
                    if (parts.Length >= 2)
                    {
                        ytmQuery = $"{parts[0].Trim()} {parts[1].Trim()}";
                    }
                }

                // 1. Prefer official YouTube Music audio track (ATV) directly
                string ytMusicUrl = await YoutubeMusicController.getYoutubeMusicUrlFromQuery(ytmQuery, onlyAtv: true);

                // 2. Fallback to Spotify ISRC -> YouTube auto-generated (- Topic) track
                if (string.IsNullOrEmpty(ytMusicUrl) && botParams.useSpotify && botParams.spotifyCredentials is not null && !string.IsNullOrWhiteSpace(spotifyTrack.Url))
                {
                    var sutils = new SpotifyController(botParams.spotifyCredentials);
                    string spotifyId = sutils.GetTrackId(spotifyTrack.Url);
                    if (!string.IsNullOrEmpty(spotifyId))
                    {
                        string isrc = await sutils.GetTrackISRC(spotifyId);
                        if (!string.IsNullOrEmpty(isrc))
                        {
                            ytMusicUrl = await YoutubeMusicController.getYoutubeMusicUrlFromISRC(isrc);
                        }
                    }
                }

                // 3. Fallback to any YTMusic result
                if (string.IsNullOrEmpty(ytMusicUrl))
                {
                    ytMusicUrl = await YoutubeMusicController.getYoutubeMusicUrlFromQuery(ytmQuery);
                }

                YoutubeVideo ytVideo = !string.IsNullOrEmpty(ytMusicUrl)
                    ? await YoutubeController.getVideoInfo(ytMusicUrl)
                    : null!;

                // 4. Last resort: regular YouTube search
                if (ytVideo is null || string.IsNullOrWhiteSpace(ytVideo.Url))
                {
                    ytVideo = await YoutubeController.getFromQuery(ytmQuery);
                }

                if (ytVideo is not null && !string.IsNullOrWhiteSpace(ytVideo.Url) && !string.IsNullOrWhiteSpace(ytVideo.Id))
                {
                    var nlt = new NewLavalinkTrack(ytVideo.Title, ytVideo.Url, ytVideo.Thumbnail, ytVideo.Duration);
                    nlt.YoutubeVideoId = ytVideo.Id;
                    nlt.SpotifyTrackId = spotifyTrack.Url;
                    nlt.FullTitle = spotifyTrack.FullTitle;
                    return nlt;
                }
            }

            return null;
        }

        public static async Task<Tuple<List<NewLavalinkTrack>, bool>> loadLavalinkTrack(IAudioService audioService, string search, bool musicTrack, int currentQueueCount)
        {
            search = search.Trim();
            var botParams = BotParameters.LoadFromJson(BotParameters.GetAppSettingsPath());
            var nltList = new List<NewLavalinkTrack>();
            bool queueLimitReached = false;

            if (RegexUtils.matchUrl(search))
            {
                YoutubeVideo ytVideo;

                if (RegexUtils.matchYoutubeUrl(search))
                {
                    search = RegexUtils.SanitizeYoutubeUrl(search);
                    ytVideo = await YoutubeController.getVideoInfo(search);

                    if (ytVideo is not null)
                    {
                        var nlt = new NewLavalinkTrack(ytVideo.Title, ytVideo.Url, ytVideo.Thumbnail, ytVideo.Duration);
                        nlt.YoutubeVideoId = ytVideo.Id;
                        nltList.Add(nlt);
                    }
                }
                else if (RegexUtils.matchYoutubePlaylistUrl(search))
                {
                    var ytVideos = await YoutubeController.getVideosFromPlaylist(search);
                    queueLimitReached = checkQueueLimit(ytVideos.Count, currentQueueCount, botParams.perServerQueueLimit);

                    if (queueLimitReached)
                    {
                        return new Tuple<List<NewLavalinkTrack>, bool>(nltList, queueLimitReached);
                    }

                    foreach (YoutubeVideo yt in ytVideos)
                    {
                        var nlt = new NewLavalinkTrack(yt.Title, yt.Url, yt.Thumbnail, yt.Duration);
                        nlt.YoutubeVideoId = yt.Id;
                        nltList.Add(nlt);
                    }
                }
                else if (RegexUtils.matchSpotifyPlaylistUrl(search) && botParams.useSpotify)
                {
                    SpotifyController sutils = new SpotifyController(botParams.spotifyCredentials!);
                    var tracks = await sutils.GetTracksFromPlaylist(search, null!, 0);

                    queueLimitReached = checkQueueLimit(tracks.Count, currentQueueCount, botParams.perServerQueueLimit);
                    if (queueLimitReached)
                    {
                        return new Tuple<List<NewLavalinkTrack>, bool>(nltList, queueLimitReached);
                    }

                    foreach (SpotifyTrack st in tracks)
                    {
                        var nlt = new NewLavalinkTrack(st.Title, st.Url, string.Empty, string.Empty);
                        nlt.FullTitle = st.FullTitle;
                        nltList.Add(nlt);
                    }
                }
                else if (RegexUtils.matchSpotifyAlbumUrl(search) && botParams.useSpotify)
                {
                    SpotifyController sutils = new SpotifyController(botParams.spotifyCredentials!);
                    var tracks = await sutils.GetTracksFromAlbum(search);

                    queueLimitReached = checkQueueLimit(tracks.Count, currentQueueCount, botParams.perServerQueueLimit);
                    if (queueLimitReached)
                    {
                        return new Tuple<List<NewLavalinkTrack>, bool>(nltList, queueLimitReached);
                    }

                    foreach (SpotifyTrack st in tracks)
                    {
                        var nlt = new NewLavalinkTrack(st.Title, st.Url, string.Empty, string.Empty);
                        nlt.FullTitle = st.FullTitle;
                        nltList.Add(nlt);
                    }
                }
                else if (RegexUtils.matchSpotifySongUrl(search) && botParams.useSpotify)
                {
                    SpotifyController sutils = new SpotifyController(botParams.spotifyCredentials!);
                    string spotifyId = sutils.GetTrackId(search);
                    string ytMusicUrl = "";

                    string isrc = await sutils.GetTrackISRC(spotifyId);
                    if (!string.IsNullOrEmpty(isrc))
                    {
                        ytMusicUrl = await YoutubeMusicController.getYoutubeMusicUrlFromISRC(isrc);
                    }

                    if (string.IsNullOrEmpty(ytMusicUrl))
                    {
                        search = await sutils.GetTrackTitle(search);
                        if (!string.IsNullOrEmpty(search))
                        {
                            ytMusicUrl = await YoutubeMusicController.getYoutubeMusicUrlFromCompleteTrackName(search, false);
                        }
                    }

                    if (!string.IsNullOrEmpty(ytMusicUrl))
                    {
                        ytVideo = await YoutubeController.getVideoInfo(ytMusicUrl);
                        if (ytVideo is not null)
                        {
                            var nlt = new NewLavalinkTrack(ytVideo.Title, ytVideo.Url, ytVideo.Thumbnail, ytVideo.Duration);
                            nlt.YoutubeVideoId = ytVideo.Id;
                            nlt.SpotifyTrackId = spotifyId;
                            nlt.FullTitle = search;
                            nltList.Add(nlt);
                        }
                    }
                }
                else if (RegexUtils.matchDeezerTrackUrl(search) || RegexUtils.matchDeezerShortLinkUrl(search))
                {
                    Tuple<string, string> trackInfo = await DeezerController.GetTrackDescription(search);
                    string ytMusicUrl = "";

                    if (!string.IsNullOrEmpty(trackInfo.Item1))
                    {
                        ytMusicUrl = await YoutubeMusicController.getYoutubeMusicUrlFromISRC(trackInfo.Item1);
                    }

                    if (string.IsNullOrEmpty(ytMusicUrl))
                    {
                        ytMusicUrl = await YoutubeMusicController.getYoutubeMusicUrlFromCompleteTrackName(trackInfo.Item2, false);
                    }

                    if (!string.IsNullOrEmpty(ytMusicUrl))
                    {
                        ytVideo = await YoutubeController.getVideoInfo(ytMusicUrl);
                        if (ytVideo is not null)
                        {
                            var nlt = new NewLavalinkTrack(ytVideo.Title, ytVideo.Url, ytVideo.Thumbnail, ytVideo.Duration);
                            nlt.YoutubeVideoId = ytVideo.Id;
                            nlt.DeezerTrackId = await DeezerController.GetTrackIdFromUrlAsync(search);
                            nlt.FullTitle = search;
                            nltList.Add(nlt);
                        }
                    }
                }
                else
                {
                    var lavalinkTrack = await loadLavalinkTrack(search, audioService, TrackSearchMode.None);
                    if (lavalinkTrack is not null)
                    {
                        nltList.Add(new NewLavalinkTrack(
                            lavalinkTrack.Title,
                            lavalinkTrack.Uri?.ToString() ?? search,
                            string.Empty,
                            string.Empty,
                            lavalinkTrack));
                    }
                }
            }
            else
            {
                switch (botParams.lavalinkCredentials!.searchEngine)
                {
                    case "youtube":
                        YoutubeVideo ytVideo;

                        if (musicTrack)
                        {
                            string ytMusicUrl = "";
                            DeezerTrack dt = await DeezerController.GetTrackFromQueryAsync(search);

                            if (!string.IsNullOrWhiteSpace(dt.Isrc))
                            {
                                ytMusicUrl = await YoutubeMusicController.getYoutubeMusicUrlFromISRC(dt.Isrc);
                            }

                            if (string.IsNullOrEmpty(ytMusicUrl))
                            {
                                ytMusicUrl = await YoutubeMusicController.getYoutubeMusicUrlFromQuery(search);
                            }

                            ytVideo = !string.IsNullOrEmpty(ytMusicUrl)
                                ? await YoutubeController.getVideoInfo(ytMusicUrl)
                                : null!;

                            if (ytVideo is null)
                            {
                                ytVideo = await YoutubeController.getFromQuery(search);
                            }
                        }
                        else
                        {
                            ytVideo = await YoutubeController.getFromQuery(search);
                        }

                        if (ytVideo is not null)
                        {
                            var nlt = new NewLavalinkTrack(ytVideo.Title, ytVideo.Url, ytVideo.Thumbnail, ytVideo.Duration);
                            nlt.YoutubeVideoId = ytVideo.Id;
                            nlt.FullTitle = search;
                            nltList.Add(nlt);
                        }
                        break;

                    case "soundcloud":
                        var scTrack = await loadLavalinkTrack(search, audioService, TrackSearchMode.SoundCloud);
                        if (scTrack is not null)
                        {
                            var nlt = new NewLavalinkTrack(scTrack.Title, scTrack.Uri?.ToString() ?? string.Empty,string.Empty,string.Empty,scTrack);
                            nlt.FullTitle = search;
                            nltList.Add(nlt);
                        }
                        break;
                }
            }

            return new Tuple<List<NewLavalinkTrack>, bool>(nltList, queueLimitReached);
        }

        public static async Task<LavalinkTrack?> loadLavalinkTrack(string query, IAudioService audioService, TrackSearchMode searchMode)
        {
            return await audioService.Tracks.LoadTrackAsync(query, searchMode);
        }

        private static bool checkQueueLimit(int itemsToAdd, int currentQueueCount, int queueLimit)
        {
            return currentQueueCount + itemsToAdd > queueLimit;
        }
    }
}