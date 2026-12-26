using YoutubeExplode;
using YoutubeExplode.Search;
using YoutubeExplode.Common;
using YoutubeExplode.Videos.Streams;
using AngleSharp.Common;

namespace Gargabot.Utils.Youtube
{
    public static class YoutubeController
    {
        private static readonly object _clientLock = new();
        private static volatile YoutubeClient _youtube = new YoutubeClient();

        public static async Task<YoutubeVideo> getVideoInfo(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return null!;

            try
            {
                YoutubeClient yc = _youtube;
                var video = await yc.Videos.GetAsync(url);
                string thumbnail = video.Thumbnails.FirstOrDefault()?.Url ?? "";
                YoutubeVideo yv = new YoutubeVideo(video.Title, url, thumbnail, video.Duration.ToString()!, video.Author.ChannelTitle, video.Engagement.ViewCount.ToString(), video.Id);
                return yv;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error in YoutubeController.getVideoInfo({url}): {ex.Message}");
                return null!;
            }
        }

        public static async Task<List<YoutubeVideo>> getVideosFromPlaylist(string url)
        {
            List<YoutubeVideo> yvs = new List<YoutubeVideo>();
            try
            {
                YoutubeClient youtube = _youtube;
                var videos = await youtube.Playlists.GetVideosAsync(url);

                foreach (var video in videos)
                {
                    YoutubeVideo yv = new YoutubeVideo(video.Title, video.Url, video.Thumbnails[0].Url, video.Duration.ToString()!, video.Author.ChannelTitle, 0.ToString(), video.Id);
                    yvs.Add(yv);
                }
                return yvs;
            }
            catch
            {
                return yvs;
            }
        }

        public static async Task<string> checkIfPlaylistHasTrack(string trackName, string url)
        {
            try
            {
                YoutubeClient youtube = _youtube;
                var videos = await youtube.Playlists.GetVideosAsync(url);

                int aux = 0;
                foreach (var video in videos)
                {
                    aux++;
                    if (video.Title.ToLower().Trim() == trackName.ToLower().Trim())
                    {
                        return video.Url;
                    }
                    else if(aux == 35) //Avoid too many checks
                    {
                        return "";
                    } 
                }
                return "";
            }
            catch
            {
                return "";
            }
        }

        public static async Task<YoutubeVideo> getFromQuery(string query)
        {
            if (string.IsNullOrWhiteSpace(query))
                return null!;

            try
            {
                var youtube = _youtube;
                await foreach (VideoSearchResult result in youtube.Search.GetVideosAsync(query.Trim()))
                {
                    string thumbnail = result.Thumbnails.FirstOrDefault()?.Url ?? "";
                    YoutubeVideo yv = new YoutubeVideo(result.Title, result.Url, thumbnail, result.Duration.ToString()!, result.Author.ChannelTitle, 0.ToString(), result.Id);
                    return yv;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error in YoutubeController.getFromQuery({query}): {ex.Message}");
            }
            return null!;
        }

        internal static string? GetItag(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return null;

            return System.Web.HttpUtility.ParseQueryString(uri.Query)["itag"];
        }

        internal static int GetAudioPriority(string url, bool preferAlternative)
        {
            return GetItag(url) switch
            {
                "140" => preferAlternative ? 1 : 0,
                "250" => preferAlternative ? 0 : 1,
                _ => 2
            };
        }

        public static async Task<string> getAudioRealUrl(string url, bool preferAlternative = false)
        {
            YoutubeClient youtube = _youtube;
            StreamManifest streamManifest;
            try
            {
                streamManifest = await youtube.Videos.Streams.GetManifestAsync(url);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                lock (_clientLock)
                {
                    // A concurrent request may have already replaced the rejected client.
                    if (ReferenceEquals(_youtube, youtube))
                    {
                        _youtube = new YoutubeClient();
                        Console.WriteLine("YouTube returned HTTP 403. Resetting the client for the next request.");
                    }
                }
                throw;
            }

            IStreamInfo? streamInfo = streamManifest.GetAudioOnlyStreams()
                .Where(x => !string.IsNullOrWhiteSpace(x.Url))
                .OrderBy(x => GetAudioPriority(x.Url, preferAlternative))
                .ThenByDescending(x => x.IsAudioLanguageDefault == true)
                .ThenByDescending(x => x.Bitrate)
                .FirstOrDefault()
                ?? (IStreamInfo?)streamManifest.GetMuxedStreams().OrderByDescending(x => x.Bitrate).FirstOrDefault();

            if (streamInfo is null || string.IsNullOrWhiteSpace(streamInfo.Url))
            {
                throw new Exception($"No playable audio stream found for {url}");
            }

            return streamInfo.Url;
        }

        public static async Task<bool> checkIfTitlesMatch(string title, string url)
        {
            try
            {
                YoutubeClient yc = _youtube;
                var video = await yc.Videos.GetAsync(url);
                if (video.Title.ToLower().Trim() == title.ToLower().Trim())
                    return true;
                else
                    return false;
            }
            catch
            {
                return false;
            }
        }

        public static async Task<string> getFistVideoFromPlaylist(string url)
        {
            try
            {
                YoutubeClient youtube = _youtube;
                var videos = await youtube.Playlists.GetVideosAsync(url);
                return videos[0].Url;
            }
            catch
            {
                return "";
            }
        }

        public static async Task<bool> checkIfVideoIsAutogeneratedByYoutube(string url)
        {
            try
            {
                YoutubeClient youtube = _youtube;
                var video = await youtube.Videos.GetAsync(url);
                if (video.Description.Trim().EndsWith("Auto-generated by YouTube."))
                    return true;
                else
                    return false;
            }
            catch
            {
                return false;
            }
        }

    }
}
