using Gargabot.Parameters;
using Gargabot.Utils.DeezerUtils;
using Gargabot.Utils.Spotify;
using System.Text.RegularExpressions;
using YoutubeExplode;
using YoutubeExplode.Common;

namespace Gargabot.Utils.Youtube
{
    public static class YoutubeMusicController
    {
        private static readonly YoutubeClient _youtube = new YoutubeClient();
        private static readonly HttpClient _http = CreateHttpClient();

        private static HttpClient CreateHttpClient()
        {
            HttpClient client = new HttpClient();
            client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:108.0) Gecko/20100101 Firefox/108.0");

            return client;
        }

        private static string extractBestYoutubeMusicVideoId(string page, bool onlyAtv = false)
        {
            if (string.IsNullOrWhiteSpace(page))
                return "";

            string unescaped = Regex.Unescape(page);

            // 1. Prefer official Audio Track Video (MUSIC_VIDEO_TYPE_ATV = Auto-generated YouTube Music song)
            var atvMatch = Regex.Match(unescaped, "\"videoId\":\"([A-Za-z0-9_-]{11})\"(?:(?!\"videoId\").){0,350}?\"musicVideoType\":\"MUSIC_VIDEO_TYPE_ATV\"");
            if (atvMatch.Success)
                return atvMatch.Groups[1].Value.Trim();

            if (onlyAtv)
                return "";

            // 2. Fallback to any non-podcast music video (OMV / UGC)
            var musicVideoMatch = Regex.Match(unescaped, "\"videoId\":\"([A-Za-z0-9_-]{11})\"(?:(?!\"videoId\").){0,350}?\"musicVideoType\":\"(?!MUSIC_VIDEO_TYPE_PODCAST_EPISODE)[^\"]+\"");
            if (musicVideoMatch.Success)
                return musicVideoMatch.Groups[1].Value.Trim();

            // 3. Fallback to queueTarget or first videoId
            var queueMatch = Regex.Match(unescaped, "\"queueTarget\":.*?\"videoId\":\"([A-Za-z0-9_-]{11})\"");
            if (queueMatch.Success)
                return queueMatch.Groups[1].Value.Trim();

            var anyMatch = Regex.Match(unescaped, "\"videoId\":\"([A-Za-z0-9_-]{11})\"");
            return anyMatch.Success ? anyMatch.Groups[1].Value.Trim() : "";
        }

        public static async Task<string> getYoutubeMusicUrlFromCompleteTrackName(string search, bool secondTry)
        {
            string url = "";

            try
            {
                string cleanQuery = search.Replace("¡]", " ").Trim();
                string expectedTitle = search.Contains("¡]")
                    ? search.Substring(0, search.IndexOf("¡]")).Trim()
                    : cleanQuery;

                string page = await getYotubeMusicSearchPage(cleanQuery);
                if (string.IsNullOrWhiteSpace(page))
                    return "";

                string unescaped = Regex.Unescape(page);

                // First check best ATV / music video match from current YTMusic search structure
                string bestVideoId = extractBestYoutubeMusicVideoId(page);
                if (!string.IsNullOrEmpty(bestVideoId))
                {
                    url = buildUrl(bestVideoId);
                    if (await YoutubeController.checkIfTitlesMatch(expectedTitle, url))
                    {
                        return url;
                    }
                }

                // Check album playlist if present and title didn't match exactly
                var playlistMatch = Regex.Match(unescaped, "\"watchPlaylistEndpoint.*?\"playlistId\":\"(.*?)\"");
                if (playlistMatch.Success && !string.IsNullOrWhiteSpace(playlistMatch.Groups[1].Value))
                {
                    string auxUrl = await YoutubeController.checkIfPlaylistHasTrack(expectedTitle, buildPlaylistUrl(playlistMatch.Groups[1].Value.Trim()));
                    if (!string.IsNullOrEmpty(auxUrl))
                    {
                        return auxUrl;
                    }
                }

                if (!secondTry && search.Contains("¡]") && search.LastIndexOf("¡]") > search.IndexOf("¡]"))
                {
                    string shorterSearch = search.Substring(0, search.LastIndexOf("¡]")).Trim();
                    string newUrl = await getYoutubeMusicUrlFromCompleteTrackName(shorterSearch, true);
                    if (!string.IsNullOrEmpty(newUrl))
                    {
                        return newUrl;
                    }
                }

                return url;
            }
            catch
            {
                return "";
            }
        }

        public static async Task<string> getYoutubeMusicUrlFromISRC(string isrc)
        {
            string url = "";
            try
            {
                YoutubeClient yc = _youtube;
                var searchResults = await yc.Search.GetVideosAsync(isrc);
                int checkedCount = 0;
                foreach (var result in searchResults)
                {
                    if (checkedCount >= 5)
                        break;
                    checkedCount++;

                    var video = await yc.Videos.GetAsync(result.Url);
                    if (video.Description.Trim().EndsWith("Auto-generated by YouTube.") ||
                        video.Author.ChannelTitle.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase))
                    {
                        url = buildUrl(video.Id);
                        break;
                    }
                }
            }
            catch { }

            return url;
        }

        public static async Task<string> getYoutubeMusicUrlFromQuery(string search, bool onlyAtv = false)
        {
            try
            {
                string cleanSearch = search.Trim();
                if (string.IsNullOrWhiteSpace(cleanSearch))
                    return "";

                string page = await getYotubeMusicSearchPage(cleanSearch);
                string videoId = extractBestYoutubeMusicVideoId(page, onlyAtv);
                return string.IsNullOrEmpty(videoId) ? "" : buildUrl(videoId);
            }
            catch
            {
                return "";
            }
        }

        public static async Task<string> getYotubeMusicSearchPage(string search)
        {
            try
            {
                return await _http.GetStringAsync($"https://music.youtube.com/search?q={Uri.EscapeDataString(search.Trim())}");
            }
            catch
            {
                return "";
            }
        }



        public static async Task<string> GetRecommendationFromVideoId(string videoId, Dictionary<string, bool> history, bool repetition=false)
        {
            string recommendationUrl = "";
            try
            {

                YoutubeClient yc = _youtube;
                string playlistId = "RD" + videoId;
                var videos = await yc.Playlists.GetVideosAsync(playlistId);

                if (videos.Count > 0)
                {
                    if (history.Count >= 10) //Avoid too many skips
                        videos = videos.OrderBy(x => Guid.NewGuid()).ToList();

                    var visitedIndices = new Dictionary<int, bool>
                    {
                        { 0, true }
                    };

                    while (visitedIndices.Count < videos.Count)
                    {
                        int index = visitedIndices.Count;

                        visitedIndices.Add(index, true);

                        if (videos[index].Id != videoId && !history.ContainsKey(videos[index].Id))
                        {
                            try
                            {
                                var video = await yc.Videos.GetAsync(videos[index].Url);

                                if (video != null && video.Description.Trim().EndsWith("Auto-generated by YouTube."))
                                {
                                    recommendationUrl = buildUrl(video.Id);
                                    break;
                                }
                                else if (video != null)
                                {
                                    try
                                    {
                                        DeezerTrack dt = await DeezerController.GetTrackFromQueryAsync(video.Title.Substring(0, Math.Min(80, video.Title.Length)));
                                        if (!string.IsNullOrEmpty(dt.Isrc))
                                            recommendationUrl = await getYoutubeMusicUrlFromISRC(dt.Isrc);

                                        if (string.IsNullOrEmpty(recommendationUrl) && !string.IsNullOrEmpty(dt.FullTitle))
                                            recommendationUrl = await getYoutubeMusicUrlFromCompleteTrackName(dt.FullTitle, false);

                                        if (string.IsNullOrEmpty(recommendationUrl))
                                            recommendationUrl = await getYoutubeMusicUrlFromQuery(video.Title.Substring(0, Math.Min(80, video.Title.Length)), onlyAtv: true);
                                    }
                                    catch { }

                                    if (string.IsNullOrEmpty(recommendationUrl) || history.ContainsKey(getVideoIdFromUrl(recommendationUrl)))
                                    {
                                        recommendationUrl = buildUrl(video.Id);
                                    }

                                    break;
                                }
                            }
                            catch
                            {
                                recommendationUrl = buildUrl(videos[index].Id);
                                break;
                            }
                        }
                    }
                    if (string.IsNullOrEmpty(recommendationUrl))
                    {
                        if (repetition)
                        {
                            return "";
                        }
                        return await GetRecommendationFromVideoId(videoId, history, true);
                    }
                }
            }
            catch(Exception ex)
            {
                Console.WriteLine(ex.ToString());
            }
            return recommendationUrl;

        }


        public static async Task<string> GetRecommendationFromVideoIdAndSpotifyArtistId(string videoId, string artistId, Dictionary<string, bool> history)
        {
            string recommendationUrl = "";
            try
            {
                YoutubeClient yc = _youtube;
                var videos = await yc.Playlists.GetVideosAsync("RD" + videoId);

                if (videos.Count > 0)
                {
                    var visitedIndices = new HashSet<int>();
                    SpotifyController sutils = new SpotifyController(BotParameters.LoadFromJson(BotParameters.GetAppSettingsPath()).spotifyCredentials!);

                    while (visitedIndices.Count < videos.Count)
                    {

                        int index = visitedIndices.Count;
                        visitedIndices.Add(index);

                        var currentVideo = videos[index];
                        if (currentVideo.Id == videoId || history.ContainsKey(currentVideo.Id))
                            continue;

                        var detailedVideo = await yc.Videos.GetAsync(currentVideo.Url);
                        bool isYtMusic = detailedVideo.Description.Trim().EndsWith("Auto-generated by YouTube.");
                        bool isTargetArtist = false;
                        string spotifyTrackId = "";

                        if (isYtMusic)
                        {
                            var descriptionLines = detailedVideo.Description.Split('\n');
                            if (descriptionLines.Length >= 3)
                            {
                                string trackInfo = descriptionLines[2].Replace("·", "-");
                                trackInfo = trackInfo.Substring(0, Math.Min(40, trackInfo.Length));
                                Tuple<string, List<string>> spotifySearch = await sutils.GetTrackAndArtistIdFromTrackName(trackInfo);
                                spotifyTrackId = spotifySearch.Item1;
                                foreach (var artist in spotifySearch.Item2)
                                {
                                    if (artist == artistId)
                                    {
                                        isTargetArtist = true;
                                        break;
                                    }
                                }
                            }
                        }
                        else
                        {
                            Tuple<string, List<string>> spotifySearch = await sutils.GetTrackAndArtistIdFromTrackName(detailedVideo.Title.Substring(0, Math.Min(80, detailedVideo.Title.Length)));
                            spotifyTrackId = spotifySearch.Item1;
                            foreach (var artist in spotifySearch.Item2)
                            {
                                if (artist == artistId)
                                {
                                    isTargetArtist = true;
                                    break;
                                }
                            }
                        }

                        if (isTargetArtist)
                        {
                            if (isYtMusic)
                            {
                                recommendationUrl = buildUrl(detailedVideo.Id);
                                break;
                            }
                            else
                            {
                                string isrc = await sutils.GetTrackISRC(spotifyTrackId);
                                if (!string.IsNullOrEmpty(isrc))
                                {
                                    recommendationUrl = await getYoutubeMusicUrlFromISRC(isrc);
                                    if (!string.IsNullOrEmpty(recommendationUrl) && !history.ContainsKey(getVideoIdFromUrl(recommendationUrl)))
                                    {
                                        break;
                                    }
                                }

                                string trackTitle = await sutils.GetTrackTitle(sutils.buildSpotifyUrl(spotifyTrackId));
                                recommendationUrl = await getYoutubeMusicUrlFromCompleteTrackName(trackTitle, false);
                                if (!string.IsNullOrEmpty(recommendationUrl) && !history.ContainsKey(getVideoIdFromUrl(recommendationUrl)))
                                {
                                    break;
                                }

                                recommendationUrl = "";
                            }
                        }
                    }

                    //No artist match found in the playlist
                    if (string.IsNullOrEmpty(recommendationUrl))
                    {
                        var topTracksTuple = await sutils.GetTopTracksFromArtistId(artistId);
                        var topTrackIds = topTracksTuple.Item1;
                        var topTrackNames = topTracksTuple.Item2;
                        int index = 0;
                        foreach (var track in topTrackIds)
                        {
                            string isrc = await sutils.GetTrackISRC(track);
                            if (!string.IsNullOrEmpty(isrc))
                            {
                                recommendationUrl = await getYoutubeMusicUrlFromISRC(isrc);
                            }

                            if (string.IsNullOrEmpty(recommendationUrl))
                            {
                                recommendationUrl = await getYoutubeMusicUrlFromCompleteTrackName(topTrackNames[index], false);
                            }

                            if (!string.IsNullOrEmpty(recommendationUrl) && !history.ContainsKey(getVideoIdFromUrl(recommendationUrl)))
                                break;

                            recommendationUrl = "";
                            index++;
                        }
                    }
                }
            }
            catch(Exception ex) {
                Console.WriteLine(ex.ToString());
            }

            return recommendationUrl;
        }



        private static string buildUrl(string videoId)
        {
            return "https://youtube.com/watch?v=" + videoId;
        }
        private static string buildPlaylistUrl(string playlistId)
        {
            return "https://youtube.com/playlist?list=" + playlistId;
        }   
        private static string getVideoIdFromUrl(string url)
        {
            string videoId = "";
            if (url.Contains("watch?v="))
            {
                videoId = url.Substring(url.IndexOf("watch?v=") + 8);
                if (videoId.Contains("&"))
                {
                    videoId = videoId.Substring(0, videoId.IndexOf("&"));
                }
            }
            return videoId;
        }

    }
}
