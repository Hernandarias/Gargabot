using Gargabot.Utils.SpotifyUtils;
using Newtonsoft.Json.Linq;

namespace Gargabot.Utils.Spotify
{
    public class SpotifyController
    {
        private static readonly HttpClient _httpClient = new HttpClient();
        private static string? _cachedToken;
        private static DateTime _tokenExpiresAt = DateTime.MinValue;
        private static readonly SemaphoreSlim _tokenLock = new SemaphoreSlim(1, 1);

        SpotifyCredentials spotifyCredentials;
        public SpotifyController(SpotifyCredentials spotifyCredentials)
        {
            this.spotifyCredentials = spotifyCredentials;
        }

        public async Task<string> GetToken()
        {
            if (!string.IsNullOrEmpty(_cachedToken) && DateTime.UtcNow < _tokenExpiresAt)
            {
                return _cachedToken;
            }

            await _tokenLock.WaitAsync();
            try
            {
                if (!string.IsNullOrEmpty(_cachedToken) && DateTime.UtcNow < _tokenExpiresAt)
                {
                    return _cachedToken;
                }

                string tokenEndpoint = "https://accounts.spotify.com/api/token";
                var parameters = new Dictionary<string, string>
                {
                    { "grant_type", "client_credentials" },
                    { "client_id", spotifyCredentials.clientId! },
                    { "client_secret", spotifyCredentials.clientSecret! }
                };

                var formContent = new FormUrlEncodedContent(parameters);

                var request = new HttpRequestMessage
                {
                    Method = HttpMethod.Post,
                    RequestUri = new Uri(tokenEndpoint),
                    Content = formContent
                };
                request.Headers.Add("Accept", "application/json");

                HttpResponseMessage response = await _httpClient.SendAsync(request);

                if (response.IsSuccessStatusCode)
                {
                    string responseBody = await response.Content.ReadAsStringAsync();
                    JObject responseJSON = JObject.Parse(responseBody);
                    if (responseJSON != null && responseJSON["access_token"] != null)
                    {
                        _cachedToken = (string)responseJSON["access_token"]!;
                        int expiresIn = (int)(responseJSON["expires_in"] ?? 3600);
                        _tokenExpiresAt = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn - 60));
                        return _cachedToken;
                    }
                    else
                        return "";
                }
                else
                {
                    return "";
                }
            }
            finally
            {
                _tokenLock.Release();
            }
        }

        public async Task<List<SpotifyTrack>> GetTracksFromPlaylist(string playlistUrl, List<SpotifyTrack> lst, int offset)
        {
            List<SpotifyTrack> tracks = new List<SpotifyTrack>();
            if(lst!=null)
            {
                tracks = lst;
            }
            string playlistId = "";
            if (string.IsNullOrEmpty(playlistUrl))
                return tracks;
            else
            {
                var uri = new Uri(playlistUrl);
                var segments = uri.AbsolutePath.Split('/');
                int playlistIndex = Array.IndexOf(segments, "playlist");
                if (playlistIndex >= 0 && playlistIndex < segments.Length - 1)
                {
                    playlistId = segments[playlistIndex + 1];
                    if (playlistId.Contains("?"))
                    {
                        playlistId = playlistId.Split('?')[0];
                    }
                }
            }

            string token = await GetToken();

            if (token == null)
                return tracks;

            string endpoint = "https://api.spotify.com/v1/playlists/" + playlistId + "/tracks?offset=" + offset + "&limit=50";

            var request = new HttpRequestMessage
            {
                Method = HttpMethod.Get,
                RequestUri = new Uri(endpoint)
            };
            request.Headers.Add("Authorization", "Bearer " + token);

            HttpResponseMessage response = await _httpClient.SendAsync(request);

            if (response.IsSuccessStatusCode)
            {
                string responseBody = await response.Content.ReadAsStringAsync();

                if (responseBody == "")
                    return tracks;

                var jsonObject = JObject.Parse(responseBody);

                foreach (var item in jsonObject["items"]!)
                {
                    var track = item["track"];
                    if(string.IsNullOrEmpty(track!.ToString()))
                    {
                        tracks.Clear();
                        break;
                    }
                    var songName = track.Value<string>("name");
                    var artists = track["artists"]!.Select(a => a.Value<string>("name")).ToList();
                    var album = track["album"];

                    string albumName = album!.Value<string>("name")!;

                    string trackTitle = songName + " ¡] " + string.Join(", ", artists) + $" ¡] ({albumName})" ;
                    
                    SpotifyTrack spotifyTrack = new SpotifyTrack(songName!, trackTitle, buildSpotifyUrl(track.Value<string>("id")!));
                    tracks.Add(spotifyTrack);
                }

            }
           
            if(tracks.Count-offset == 50)
            {
                return await GetTracksFromPlaylist(playlistUrl, tracks, offset+50);
            }
            else
            {
                return tracks;
            }

        }

        public async Task<string> GetTrackISRC(string trackId)
        {
            string token = await GetToken();

            if (token == null)
                return "";

            string endpoint = "https://api.spotify.com/v1/tracks/" + trackId;

            var request = new HttpRequestMessage
            {
                Method = HttpMethod.Get,
                RequestUri = new Uri(endpoint)
            };
            request.Headers.Add("Authorization", "Bearer " + token);

            HttpResponseMessage response = await _httpClient.SendAsync(request);

            if (response.IsSuccessStatusCode)
            {
                string responseBody = await response.Content.ReadAsStringAsync();
                JObject responseJson = JObject.Parse(responseBody);

                if (responseJson == null)
                    return "";

                if (responseJson["external_ids"] == null)
                    return "";

                if (responseJson["external_ids"]!["isrc"] == null)
                    return "";

                string isrc = (string)responseJson["external_ids"]!["isrc"]!;

                return isrc;
            }
            else
            {
                return "";
            }
        }


        public async Task<List<SpotifyTrack>> GetTracksFromAlbum(string albumUrl)
        {
            List<SpotifyTrack> tracks = new List<SpotifyTrack>();
            string albumId = "";
            if (string.IsNullOrEmpty(albumUrl))
                return tracks;
            else
            {
                var uri = new Uri(albumUrl);
                var segments = uri.AbsolutePath.Split('/');
                int playlistIndex = Array.IndexOf(segments, "album");
                if (playlistIndex >= 0 && playlistIndex < segments.Length - 1)
                {
                    albumId = segments[playlistIndex + 1];
                    if (albumId.Contains("?"))
                    {
                        albumId = albumId.Split('?')[0];
                    }
                }
            }

            string token = await GetToken();

            if (token == null)
                return tracks;

            string endpoint = "https://api.spotify.com/v1/albums/" + albumId;

            var request = new HttpRequestMessage
            {
                Method = HttpMethod.Get,
                RequestUri = new Uri(endpoint)
            };
            request.Headers.Add("Authorization", "Bearer " + token);

            HttpResponseMessage response = await _httpClient.SendAsync(request);

            if (response.IsSuccessStatusCode)
            {
                string responseBody = await response.Content.ReadAsStringAsync();

                if (responseBody == "")
                    return tracks;

                var jsonObject = JObject.Parse(responseBody);

                string albumName = (string)jsonObject["name"]!;

                foreach (var item in jsonObject["tracks"]!["items"]!)
                {
                    var songName = item.Value<string>("name");
                    var artists = item["artists"]!.Select(a => a.Value<string>("name")).ToList();

                    string trackTitle = songName + " ¡] " + string.Join(", ", artists) + $" ¡] ({albumName})";

                    SpotifyTrack spotifyTrack = new SpotifyTrack(songName!, trackTitle, buildSpotifyUrl(item.Value<string>("id")!));
                    tracks.Add(spotifyTrack);
                }
            }

            return tracks;

        }

        public async Task<string> GetTrackTitle(string trackUrl)
        {
            string token = await GetToken();

            if (token == null)
                return "";

            string endpoint = "https://api.spotify.com/v1/tracks/" + GetTrackId(trackUrl);

            var request = new HttpRequestMessage
            {
                Method = HttpMethod.Get,
                RequestUri = new Uri(endpoint)
            };
            request.Headers.Add("Authorization", "Bearer " + token);

            HttpResponseMessage response = await _httpClient.SendAsync(request);

            if (response.IsSuccessStatusCode)
            {
                string responseBody = await response.Content.ReadAsStringAsync();
                JObject responseJson = JObject.Parse(responseBody);
                if (responseJson == null)
                    return "";

                string trackSearchTitle = "";

                string trackTitle = (string)responseJson["name"]!;

                trackSearchTitle += trackTitle + " ¡] ";

                JArray artistsArray = (JArray)responseJson["artists"]!;
                foreach (JObject artist in artistsArray)
                {
                    string artistName = (string)artist["name"]!;
                    trackSearchTitle += artistName + ", ";
                }

                var album = responseJson["album"]!;
                string albumName = album.Value<string>("name")!;

                trackSearchTitle = trackSearchTitle.Substring(0, trackSearchTitle.Length - 2) + $" ¡] ({albumName})";
                return trackSearchTitle;
            }
            else
            {
                return "";
            }
        }

        public async Task<Tuple<string, List<string>>> GetTrackAndArtistIdFromTrackName(string name)
        {
            string trackId = "";
            List<string> artistIds = new List<string>();
            string token = await GetToken();
            if (token == null)
                return new Tuple<string, List<string>>("", []);
            string endpoint = "https://api.spotify.com/v1/search?q=" + Uri.EscapeDataString(name) + "&type=track";
            var request = new HttpRequestMessage
            {
                Method = HttpMethod.Get,
                RequestUri = new Uri(endpoint)
            };
            request.Headers.Add("Authorization", "Bearer " + token);

            HttpResponseMessage response = await _httpClient.SendAsync(request);

            if (response.IsSuccessStatusCode)
            {
                string responseBody = await response.Content.ReadAsStringAsync();
                JObject responseJson = JObject.Parse(responseBody);
                if (responseJson == null)
                    return new Tuple<string, List<string>>("", []);
                JArray tracks = (JArray)responseJson["tracks"]!["items"]!;

                if (tracks.Count > 0)
                {
                    trackId = (string)tracks[0]["id"]!;
                    foreach (var artist in tracks[0]["artists"]!)
                    {
                        artistIds.Add((string)artist["id"]!);
                    }

                    foreach (var track in tracks)
                    {
                        string trackName = (string)track["name"]!;
                        string trackNameNormalized = new string(trackName.Where(c => char.IsLetterOrDigit(c)).ToArray()).ToLower();
                        string nameNormalized = new string(name.Where(c => char.IsLetterOrDigit(c)).ToArray()).ToLower();
                        if (trackNameNormalized.Contains(nameNormalized))
                        {
                            trackId = (string)track["id"]!;
                            artistIds = new List<string>();
                            foreach (var artist in track["artists"]!)
                            {
                                artistIds.Add((string)artist["id"]!);
                            }
                            break;
                        }
                    }
                }
            }
            return new Tuple<string, List<string>>(trackId, artistIds);
        }

        

        public async Task<Tuple<string, string>> GetArtistIdAndTrackFromArtistName(string name)
        {
            string artistId = "";
            string trackId = "";
            string token = await GetToken();
            string endpoint = "https://api.spotify.com/v1/search?q=" + Uri.EscapeDataString(name) + "&type=artist&limit=1";
            var request = new HttpRequestMessage
            {
                Method = HttpMethod.Get,
                RequestUri = new Uri(endpoint)
            };
            request.Headers.Add("Authorization", "Bearer " + token);

            HttpResponseMessage response = await _httpClient.SendAsync(request);

            if (response.IsSuccessStatusCode)
            {
                string responseBody = await response.Content.ReadAsStringAsync();
                JObject responseJson = JObject.Parse(responseBody);
                if (responseJson == null)
                    return new Tuple<string, string>("", "");
                JArray artists = (JArray)responseJson["artists"]!["items"]!;
                if (artists.Count > 0)
                {
                    artistId = (string)artists[0]["id"]!;
                }
            }   
            token = await GetToken();
            if (artistId != "")
            {
                trackId = await GetRandomTopTrackFromArtistId(artistId);
            }   
            return new Tuple<string, string>(artistId, buildSpotifyUrl(trackId));
        }   

        public async Task<string> GetRandomTopTrackFromArtistId(string artistId)
        {
            string token = await GetToken();
            string endpoint = "https://api.spotify.com/v1/artists/" + artistId + "/top-tracks";
            var request = new HttpRequestMessage
            {
                Method = HttpMethod.Get,
                RequestUri = new Uri(endpoint)
            };
            request.Headers.Add("Authorization", "Bearer " + token);

            HttpResponseMessage response = await _httpClient.SendAsync(request);

            if (response.IsSuccessStatusCode)
            {
                string responseBody = await response.Content.ReadAsStringAsync();
                JObject responseJson = JObject.Parse(responseBody);
                if (responseJson == null)
                    return "";
                JArray tracks = (JArray)responseJson["tracks"]!;
                if (tracks.Count > 0)
                {
                    Random random = new Random();
                    int randomIndex = random.Next(tracks.Count);
                    return (string)tracks[randomIndex]["id"]!;
                }
            }
            return "";
        }

        public async Task<Tuple<List<string>, List<string>>> GetTopTracksFromArtistId(string artistId)
        {
            string token = await GetToken();
            string endpoint = "https://api.spotify.com/v1/artists/" + artistId + "/top-tracks";
            List<string> trackTitles = new List<string>();
            List<string> trackIds = new List<string>();
            Tuple<List<string>, List<string>> result = new Tuple<List<string>, List<string>>(trackIds, trackTitles);

            var request = new HttpRequestMessage
            {
                Method = HttpMethod.Get,
                RequestUri = new Uri(endpoint)
            };
            request.Headers.Add("Authorization", "Bearer " + token);

            HttpResponseMessage response = await _httpClient.SendAsync(request);

            if (response.IsSuccessStatusCode)
            {
                string responseBody = await response.Content.ReadAsStringAsync();
                JObject responseJson = JObject.Parse(responseBody);

                if (responseJson == null)
                    return result;

                JArray tracks = (JArray)responseJson["tracks"]!;
                if (tracks.Count > 0)
                {
                    foreach (var track in tracks)
                    {
                        string trackSearchTitle = "";

                        string trackTitle = (string)track["name"]!;
                        trackSearchTitle += trackTitle + " ¡] ";

                        JArray artistsArray = (JArray)track["artists"]!;
                        foreach (JObject artist in artistsArray)
                        {
                            string artistName = (string)artist["name"]!;
                            trackSearchTitle += artistName + ", ";
                        }

                        JObject album = (JObject)track["album"]!;
                        string albumName = album.Value<string>("name")!;

                        trackSearchTitle = trackSearchTitle.Substring(0, trackSearchTitle.Length - 2) + $" ¡] ({albumName})";

                        trackTitles.Add(trackSearchTitle);
                        trackIds.Add((string)track["id"]!);

                    }
                }
            }
            return result;
        }

        public async Task<List<SpotifyTrack>> GetInitialArtistTracksAsync(string artistId)
        {
            List<SpotifyTrack> tracks = new List<SpotifyTrack>();
            string token = await GetToken();
            if (string.IsNullOrEmpty(token)) return tracks;

            string endpoint = "https://api.spotify.com/v1/artists/" + artistId + "/top-tracks";
            var request = new HttpRequestMessage
            {
                Method = HttpMethod.Get,
                RequestUri = new Uri(endpoint)
            };
            request.Headers.Add("Authorization", "Bearer " + token);

            HttpResponseMessage response = await _httpClient.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                string responseBody = await response.Content.ReadAsStringAsync();
                JObject responseJson = JObject.Parse(responseBody);
                if (responseJson != null && responseJson["tracks"] is JArray trackItems)
                {
                    foreach (var item in trackItems)
                    {
                        var songName = item.Value<string>("name");
                        var artists = item["artists"]?.Select(a => a.Value<string>("name")).ToList() ?? new List<string?>();
                        var album = item["album"];
                        string albumName = album?.Value<string>("name") ?? "";

                        string trackTitle = songName + " ¡] " + string.Join(", ", artists) + $" ¡] ({albumName})";
                        string trackId = item.Value<string>("id") ?? "";
                        if (!string.IsNullOrEmpty(songName) && !string.IsNullOrEmpty(trackId))
                        {
                            tracks.Add(new SpotifyTrack(songName, trackTitle, buildSpotifyUrl(trackId)));
                        }
                    }
                }
            }

            return tracks;
        }

        public async Task<List<SpotifyTrack>> GetArtistDiscographyTracksAsync(string artistId, HashSet<string> existingTrackTitles, int maxTracks = 150)
        {
            List<SpotifyTrack> result = new List<SpotifyTrack>();
            string token = await GetToken();
            if (string.IsNullOrEmpty(token)) return result;

            string albumsEndpoint = $"https://api.spotify.com/v1/artists/{artistId}/albums?include_groups=album,single&limit=20";
            var albumsRequest = new HttpRequestMessage(HttpMethod.Get, new Uri(albumsEndpoint));
            albumsRequest.Headers.Add("Authorization", "Bearer " + token);

            HttpResponseMessage albumsResponse = await _httpClient.SendAsync(albumsRequest);
            if (!albumsResponse.IsSuccessStatusCode) return result;

            string albumsJsonStr = await albumsResponse.Content.ReadAsStringAsync();
            JObject albumsObj = JObject.Parse(albumsJsonStr);
            if (albumsObj["items"] is not JArray albumItems) return result;

            foreach (var album in albumItems)
            {
                string? albumId = album.Value<string>("id");
                string albumName = album.Value<string>("name") ?? "";
                if (string.IsNullOrEmpty(albumId)) continue;

                string tracksEndpoint = $"https://api.spotify.com/v1/albums/{albumId}/tracks?limit=50";
                var tracksRequest = new HttpRequestMessage(HttpMethod.Get, new Uri(tracksEndpoint));
                tracksRequest.Headers.Add("Authorization", "Bearer " + token);

                HttpResponseMessage tracksResponse = await _httpClient.SendAsync(tracksRequest);
                if (!tracksResponse.IsSuccessStatusCode) continue;

                string tracksJsonStr = await tracksResponse.Content.ReadAsStringAsync();
                JObject tracksObj = JObject.Parse(tracksJsonStr);
                if (tracksObj["items"] is not JArray trackItems) continue;

                foreach (var t in trackItems)
                {
                    string songName = t.Value<string>("name") ?? "";
                    string trackId = t.Value<string>("id") ?? "";
                    if (string.IsNullOrEmpty(songName) || string.IsNullOrEmpty(trackId)) continue;

                    string normalized = songName.Trim().ToLowerInvariant();
                    if (!existingTrackTitles.Add(normalized)) continue;

                    var artists = t["artists"]?.Select(a => a.Value<string>("name")).ToList() ?? new List<string?>();
                    string fullTitle = songName + " ¡] " + string.Join(", ", artists) + $" ¡] ({albumName})";
                    result.Add(new SpotifyTrack(songName, fullTitle, buildSpotifyUrl(trackId)));

                    if (result.Count >= maxTracks) break;
                }

                if (result.Count >= maxTracks) break;
            }

            if (existingTrackTitles.Count < 15)
            {
                var relatedTracks = await GetRelatedArtistsTracksAsync(artistId, existingTrackTitles);
                result.AddRange(relatedTracks);
            }

            Random rng = new Random();
            int n = result.Count;
            while (n > 1)
            {
                n--;
                int k = rng.Next(n + 1);
                (result[k], result[n]) = (result[n], result[k]);
            }

            return result;
        }

        public async Task<List<SpotifyTrack>> GetRelatedArtistsTracksAsync(string artistId, HashSet<string> existingTrackTitles, int maxArtists = 4)
        {
            List<SpotifyTrack> result = new List<SpotifyTrack>();
            string token = await GetToken();
            if (string.IsNullOrEmpty(token)) return result;

            string endpoint = $"https://api.spotify.com/v1/artists/{artistId}/related-artists";
            var request = new HttpRequestMessage(HttpMethod.Get, new Uri(endpoint));
            request.Headers.Add("Authorization", "Bearer " + token);

            HttpResponseMessage response = await _httpClient.SendAsync(request);
            if (!response.IsSuccessStatusCode) return result;

            string jsonStr = await response.Content.ReadAsStringAsync();
            JObject obj = JObject.Parse(jsonStr);
            if (obj["artists"] is not JArray artists) return result;

            int count = 0;
            foreach (var artist in artists)
            {
                string? relArtistId = artist.Value<string>("id");
                if (string.IsNullOrEmpty(relArtistId)) continue;

                var topTracks = await GetInitialArtistTracksAsync(relArtistId);
                foreach (var t in topTracks)
                {
                    string normalized = t.Title.Trim().ToLowerInvariant();
                    if (existingTrackTitles.Add(normalized))
                    {
                        result.Add(t);
                    }
                }

                count++;
                if (count >= maxArtists) break;
            }

            return result;
        }



        public string GetTrackId(string trackUrl)
        {
            string trackId = "";
            if (string.IsNullOrEmpty(trackUrl))
                return "";
            else
            {
                var uri = new Uri(trackUrl);
                var segments = uri.AbsolutePath.Split('/');
                int trackIndex = Array.IndexOf(segments, "track");
                if (trackIndex >= 0 && trackIndex < segments.Length - 1)
                {
                    trackId = segments[trackIndex + 1];
                    if (trackId.Contains("?"))
                    {
                        trackId = trackId.Split('?')[0];
                    }
                }
            }
            return trackId;
        }

        public string buildSpotifyUrl(string id)
        {
            return "https://open.spotify.com/track/" + id;
        }


    }
}
