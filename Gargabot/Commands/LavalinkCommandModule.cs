using DSharpPlus;
using DSharpPlus.CommandsNext;
using DSharpPlus.CommandsNext.Attributes;
using DSharpPlus.Entities;
using DSharpPlus.EventArgs;
using Gargabot.AudioSessions;
using Gargabot.Messages;
using Gargabot.Utils;
using Gargabot.Utils.DiscordUtils;
using Gargabot.Utils.FMRadioUtils;
using Gargabot.Utils.LavalinkUtilities;
using Gargabot.Utils.Spotify;
using Gargabot.Utils.SpotifyUtils;
using Gargabot.Utils.Youtube;
using Lavalink4NET.Clients;
using Lavalink4NET.Events.Players;
using Lavalink4NET.Players;
using Lavalink4NET.Players.Queued;
using Lavalink4NET.Rest.Entities.Tracks;
using Microsoft.Extensions.Options;
using System.Text.Json;

namespace Gargabot.Commands
{
    public class LavalinkCommandModule : UniversalCommandModule
    {
        private sealed class FmRadioSelectionSession
        {
            public ulong UserId { get; set; }
            public List<RadioBrowserStation> Results { get; set; } = new();
        }

        private readonly Dictionary<string, FmRadioSelectionSession> fmRadioSelections = new();
        private readonly Dictionary<ulong, LavalinkVoiceSession> perServerSession = new();
        private readonly Dictionary<ulong, QueuedLavalinkPlayer> activePlayers = new();
        private readonly Dictionary<ulong, Task> playbackWatchers = new();

        private int playbackEventsRegistered;
        private const int MaxPlaybackRetries = 2;
        private const int DefaultVolume = 100;
        private const int MinVolume = 0;
        private const int MaxVolume = 200;
        private const int VolumeStep = 10;

        public LavalinkCommandModule()
        {
            Program.OnPauseButtonPressed += HandlePauseButton;
            Program.OnSkipButtonPressed += HandleSkipButton;
            Program.OnStopButtonPressed += HandleStopButton;
            Program.OnLoopButtonPressed += HandleLoopButton;
            Program.OnQueueButtonPressed += HandleQueueButton;
            Program.OnShuffleButtonPressed += HandleShuffleButton;
            Program.OnVolumeDownButtonPressed += HandleVolumeDownButton;
            Program.OnVolumeUpButtonPressed += HandleVolumeUpButton;
            Program.OnFmRadioSelectPressed += HandleFmRadioSelect;
        }

        [Command("play")]
        public async Task Play(CommandContext ctx, [RemainingText] string search)
        {
            await PlayInternal(ctx, search, false, false);
        }

        [Command("playnext")]
        public async Task PlayNext(CommandContext ctx, [RemainingText] string search)
        {
            await PlayInternal(ctx, search, true, false);
        }

        private async Task PlayInternal(CommandContext ctx, string search, bool next, bool fm)
        {
            if (string.IsNullOrWhiteSpace(search))
            {
                return;
            }

            if (ctx.Member?.VoiceState is null)
            {
                await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.NOT_IN_A_VOICE_CHANNEL)));
                return;
            }

            ulong serverId = ctx.Guild.Id;
            ulong channelId = ctx.Channel.Id;
            DiscordChannel channel = ctx.Channel;

            var player = GetPlayer(serverId);

            if (!AreBotAndCallerInTheSameChannel(ctx) && player is not null)
            {
                await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.BOT_ALREADY_IN_ANOTHER_VOICE_CHANNEL)));
                return;
            }

            if (!perServerSession.ContainsKey(serverId))
            {
                perServerSession[serverId] = new LavalinkVoiceSession
                {
                    Joined = false,
                    CallerTextChannelId = channelId,
                    HeavyOperationOngoing = false,
                    Volume = DefaultVolume
                };
            }
            else if (perServerSession[serverId].HeavyOperationOngoing)
            {
                await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.HEAVY_OPERATION_ONGOING)));
                return;
            }
            else if (perServerSession[serverId].Queue.Count + 1 > botParams.perServerQueueLimit)
            {
                await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.QUEUE_LIMIT_REACHED)));
                return;
            }
            else if (perServerSession[serverId].RadioMode || perServerSession[serverId].ArtistRadioMode)
            {
                await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.RADIO_MODE_IS_ENABLED)));
                return;
            }

            bool firstJoin = false;
            bool validJoinAudio = false;

            if (player is null)
            {
                player = await RetrievePlayerAsync(ctx, connectToVoiceChannel: true);

                if (player is null)
                {
                    await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.GET_LAVALINK_CONNECTION_ERROR)));
                    return;
                }

                firstJoin = true;
                perServerSession[serverId].Joined = true;
            }

            bool isMusic = false;
            search = search.Trim();

            if (search.StartsWith("[!music]", StringComparison.OrdinalIgnoreCase))
            {
                search = search.Remove(0, 8).Trim();
                isMusic = true;
            }
            else if (search.StartsWith("[!artistradio]", StringComparison.OrdinalIgnoreCase) && firstJoin)
            {
                if (!isSpotifyEnabled())
                {
                    await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.NO_SPOTIFY_CREDENTIALS)));
                    return;
                }

                search = search.Remove(0, 14).Trim();
                Tuple<string, string> artistIdAndTrack = await LavalinkController.getArtistIdAndTrackFromName(search);

                if (artistIdAndTrack.Item1 is not null && artistIdAndTrack.Item2 is not null)
                {
                    string artistId = artistIdAndTrack.Item1;
                    perServerSession[serverId].ArtistRadioArtistId = artistId;
                    perServerSession[serverId].ArtistRadioMode = true;
                    perServerSession[serverId].CurrentRadioHistory = new Dictionary<string, bool>();
                    perServerSession[serverId].RadioSeedVideoId = null;
                    perServerSession[serverId].ArtistRadioTrackPool.Clear();
                    perServerSession[serverId].PlayedArtistTracks.Clear();
                    perServerSession[serverId].ExistingArtistTrackTitles.Clear();

                    var sutils = new SpotifyController(botParams.spotifyCredentials!);
                    var initialTracks = await sutils.GetInitialArtistTracksAsync(artistId);
                    if (initialTracks.Count > 0)
                    {
                        var firstTrack = initialTracks[0];
                        search = firstTrack.Url;
                        perServerSession[serverId].PlayedArtistTracks.Add(firstTrack);
                        perServerSession[serverId].ExistingArtistTrackTitles.Add(firstTrack.Title.Trim().ToLowerInvariant());

                        for (int i = 1; i < initialTracks.Count; i++)
                        {
                            perServerSession[serverId].ArtistRadioTrackPool.Add(initialTracks[i]);
                            perServerSession[serverId].ExistingArtistTrackTitles.Add(initialTracks[i].Title.Trim().ToLowerInvariant());
                        }
                    }
                    else
                    {
                        search = artistIdAndTrack.Item2;
                    }

                    ulong currentServerId = serverId;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (perServerSession.TryGetValue(currentServerId, out var sess) && sess.ArtistRadioMode)
                            {
                                var moreTracks = await sutils.GetArtistDiscographyTracksAsync(artistId, sess.ExistingArtistTrackTitles);
                                lock (sess.ArtistRadioTrackPool)
                                {
                                    sess.ArtistRadioTrackPool.AddRange(moreTracks);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"Error loading artist discography in background: {ex}");
                        }
                    });
                }
                else
                {
                    await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.ARTIST_NOT_FOUND)));
                    return;
                }
            }

            perServerSession[serverId].HeavyOperationOngoing = true;

            Tuple<List<NewLavalinkTrack>, bool> tuple;
            try
            {
                tuple = await LavalinkController.loadLavalinkTrack(Program.AudioService, search, isMusic, perServerSession[serverId].Queue.Count);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error loading track for '{search}': {ex}");
                tuple = new Tuple<List<NewLavalinkTrack>, bool>(new List<NewLavalinkTrack>(), false);
            }
            finally
            {
                perServerSession[serverId].HeavyOperationOngoing = false;
            }

            if (tuple.Item2)
            {
                await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.QUEUE_LIMIT_REACHED)));
                return;
            }

            List<NewLavalinkTrack> nltList = tuple.Item1;

            if (nltList.Count == 0)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.NO_TRACKS_FOUND_FOR_SEARCH, search)));

                if (perServerSession[serverId].Joined && player.CurrentTrack is null && perServerSession[serverId].Queue.Count <= 0)
                {
                    await StopCommand(ctx);
                }

                return;
            }

            if (next)
            {
                nltList.Reverse();

                foreach (NewLavalinkTrack nlt in nltList)
                {
                    perServerSession[serverId].Queue.AddFirst(nlt);
                    if (fm)
                        break;
                }
            }
            else
            {
                foreach (NewLavalinkTrack nlt in nltList)
                {
                    perServerSession[serverId].Queue.AddLast(nlt);
                    if (fm)
                        break;
                }
            }

            if (tuple.Item1.Count == 1 || fm)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(tuple.Item1[0].Url, tuple.Item1[0].FinalTitle, messageManager.GetMessage(Message.ADDED_TO_QUEUE_IN_POSITION, 1)));
            }
            else
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.MULTIPLE_TRACKS_ADDED_TO_QUEUE, tuple.Item1.Count)));
            }

            if (firstJoin && botParams.allowJoinAudio && botParams.joinAudiosList!.Count > 0)
            {
                Random r = new();
                int index = r.Next(0, botParams.joinAudiosList.Count);
                string joinSearch = botParams.joinAudiosList[index];

                var joinTuple = await LavalinkController.loadLavalinkTrack(Program.AudioService, joinSearch, false, 0);

                foreach (NewLavalinkTrack t in joinTuple.Item1)
                {
                    validJoinAudio = true;
                    perServerSession[serverId].Queue.AddFirst(t);
                }
            }

            if (player.CurrentTrack is null && !perServerSession[serverId].IsStartingPlayback)
            {
                await PlayNextTrack(player, serverId, channelId, validJoinAudio);
            }
        }

        private async Task<QueuedLavalinkPlayer?> RetrievePlayerAsync(CommandContext ctx, bool connectToVoiceChannel)
        {
            ulong guildId = ctx.Guild.Id;
            ulong? memberVoiceChannel = ctx.Member?.VoiceState?.Channel?.Id;

            PlayerChannelBehavior channelBehavior;

            if (connectToVoiceChannel)
            {
                channelBehavior = PlayerChannelBehavior.Join;
            }
            else
            {
                channelBehavior = PlayerChannelBehavior.None;
            }

            var retrieveOptions = new PlayerRetrieveOptions(ChannelBehavior: channelBehavior, VoiceStateBehavior: MemberVoiceStateBehavior.RequireSame);

            int initialVolume = DefaultVolume;
            if (perServerSession.ContainsKey(guildId))
            {
                initialVolume = Math.Clamp(perServerSession[guildId].Volume, MinVolume, MaxVolume);
            }

            var playerOptions = new QueuedLavalinkPlayerOptions
            {
                InitialVolume = initialVolume / 100f
            };

            var result = await Program.AudioService.Players.RetrieveAsync(guildId,memberVoiceChannel, PlayerFactory.Queued, Options.Create(playerOptions), retrieveOptions: retrieveOptions).ConfigureAwait(false);

            if (!result.IsSuccess || result.Player is null)
            {
                return null;
            }

            activePlayers[guildId] = result.Player;
            return result.Player;
        }

        private QueuedLavalinkPlayer? GetPlayer(ulong guildId)
        {
            if (activePlayers.TryGetValue(guildId, out var player))
            {
                return player;
            }
            else
            {
                return null;
            }
        }

        private async Task PlayNextTrack(QueuedLavalinkPlayer player, ulong serverId, ulong channelId, bool joinAudio)
        {
            if (!perServerSession.TryGetValue(serverId, out var session) || session.Queue.Count == 0)
            {
                return;
            }

            if (session.IsStartingPlayback)
            {
                return;
            }

            session.IsStartingPlayback = true;

            try
            {
                var guild = Program.Discord.Guilds[serverId];
                DiscordChannel channel = guild.GetChannel(channelId);
                DiscordChannel voiceChannel = guild.GetChannel(player.VoiceChannelId);

                if (voiceChannel.Users.Count <= 1)
                {
                    await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.AFK_DISCONNECT)));
                    await DisconnectFromVoiceChannel(player, channel, serverId);
                    return;
                }

                if (session.IsPaused)
                {
                    await player.ResumeAsync();
                    session.IsPaused = false;
                }

                if (player.CurrentTrack is not null)
                {
                    return;
                }

                bool currentJoinAudio = joinAudio;

                while (session.Queue.Count > 0 && player.CurrentTrack is null)
                {
                    NewLavalinkTrack queuedTrack = session.Queue.First!.Value;
                    NewLavalinkTrack nlt = queuedTrack;

                    if ((session.RadioMode || session.ArtistRadioMode) && string.IsNullOrWhiteSpace(session.RadioSeedVideoId) && !string.IsNullOrWhiteSpace(nlt.YoutubeVideoId))
                    {
                        session.RadioSeedVideoId = nlt.YoutubeVideoId;
                    }

                    if (!currentJoinAudio && RegexUtils.matchSpotifySongUrl(nlt.Url))
                    {
                        var tuple = await LavalinkController.loadLavalinkTrack(Program.AudioService, nlt.Url, true, session.Queue.Count);

                        if (!perServerSession.TryGetValue(serverId, out var currentSession) || !ReferenceEquals(currentSession, session))
                        {
                            return;
                        }

                        if (tuple.Item1.Count > 0)
                        {
                            nlt = tuple.Item1[0];
                        }
                    }

                    if ((session.RadioMode || session.ArtistRadioMode) && string.IsNullOrWhiteSpace(session.RadioSeedVideoId) && !string.IsNullOrWhiteSpace(nlt.YoutubeVideoId))
                    {
                        session.RadioSeedVideoId = nlt.YoutubeVideoId;
                    }

                    if (nlt.Track is null)
                    {
                        if (string.IsNullOrWhiteSpace(nlt.Url))
                        {
                            Console.WriteLine($"Invalid track URL on guild {serverId}. Skipping to next track.");

                            if (session.Queue.Count > 0 && ReferenceEquals(session.Queue.First!.Value, queuedTrack))
                            {
                                session.Queue.RemoveFirst();
                            }

                            currentJoinAudio = false;
                            continue;
                        }

                        string realAudioURL = "";
                        const int maxRetries = 3;
                        int retryCount = 0;
                        bool success = false;

                        while (retryCount < maxRetries && !success)
                        {
                            try
                            {
                                realAudioURL = await YoutubeController.getAudioRealUrl(nlt.Url);
                                success = true;
                            }
                            catch (Exception ex)
                            {
                                retryCount++;
                                Console.WriteLine($"Retry {retryCount}/{maxRetries} getting real audio URL for {nlt.Url}: {ex.Message}");

                                if (retryCount >= maxRetries)
                                {
                                    if (session.Queue.Count > 1 || session.RadioMode || session.ArtistRadioMode)
                                    {
                                        Console.WriteLine($"Error getting real audio URL for {nlt.Url} after {maxRetries} retries. Skipping to next track.");
                                        Console.WriteLine(ex);

                                        if (session.Queue.Count > 0 && ReferenceEquals(session.Queue.First!.Value, queuedTrack))
                                        {
                                            session.Queue.RemoveFirst();
                                        }

                                        currentJoinAudio = false;
                                        break;
                                    }
                                    else
                                    {
                                        await DisconnectFromVoiceChannel(player, channel, serverId);
                                        return;
                                    }
                                }

                                await Task.Delay(300);
                            }
                        }

                        if (!success)
                        {
                            continue;
                        }

                        nlt.Track = await LavalinkController.loadLavalinkTrack(realAudioURL, Program.AudioService, TrackSearchMode.None);

                        if (nlt.Track is null)
                        {
                            Console.WriteLine($"Lavalink failed to load resolved audio stream for {nlt.Url} on guild {serverId}.");
                        }

                        if (!perServerSession.TryGetValue(serverId, out var currentSession) || !ReferenceEquals(currentSession, session))
                        {
                            return;
                        }
                    }

                    if (nlt.Track is null)
                    {
                        if (session.Queue.Count > 1 || session.RadioMode || session.ArtistRadioMode)
                        {
                            if (session.Queue.Count > 0 && ReferenceEquals(session.Queue.First!.Value, queuedTrack))
                            {
                                session.Queue.RemoveFirst();
                            }

                            currentJoinAudio = false;
                            continue;
                        }
                        else
                        {
                            await DisconnectFromVoiceChannel(player, channel, serverId);
                            return;
                        }
                    }

                    if (!currentJoinAudio)
                    {
                        DiscordEmbedBuilder embed;
                        string initialTimestamp = "";
                        if (!string.IsNullOrEmpty(nlt.Duration))
                            initialTimestamp = "00:00:00";
                        if (string.IsNullOrEmpty(nlt.ThumbnailUrl))
                            embed = CustomEmbedBuilder.CreateEmbed(nlt.Url, nlt.FinalTitle, messageManager.GetMessage(Message.PLAYING_ON, guild.Name), $"{initialTimestamp} - {nlt.Duration}");
                        else
                            embed = CustomEmbedBuilder.CreateEmbed(nlt.Url, nlt.FinalTitle, messageManager.GetMessage(Message.PLAYING_ON, guild.Name), $"{initialTimestamp} - {nlt.Duration}", nlt.ThumbnailUrl);

                        var messageWithButtons = CustomEmbedBuilder.CreatePlayEmbed(embed);
                        await channel.SendMessageAsync(messageWithButtons);

                        if (!perServerSession.TryGetValue(serverId, out var currentSession) || !ReferenceEquals(currentSession, session))
                        {
                            return;
                        }

                        session.LastTrackPlayed = new NewLavalinkTrack(nlt);
                    }

                    session.IsPlayingJoinAudio = currentJoinAudio;

                    if (!string.IsNullOrEmpty(nlt.YoutubeVideoId) && (session.RadioMode || session.ArtistRadioMode))
                    {
                        if (session.CurrentRadioHistory is null)
                        {
                            session.CurrentRadioHistory = new Dictionary<string, bool>();
                        }

                        if (string.IsNullOrWhiteSpace(session.RadioSeedVideoId))
                        {
                            session.RadioSeedVideoId = nlt.YoutubeVideoId;
                        }

                        if (!session.CurrentRadioHistory.ContainsKey(nlt.YoutubeVideoId))
                        {
                            session.CurrentRadioHistory.Add(nlt.YoutubeVideoId, true);
                        }
                    }

                    if (Interlocked.Exchange(ref playbackEventsRegistered, 1) == 0)
                    {
                        Program.AudioService.TrackException += HandleTrackException;
                    }

                    session.IsSkipped = false;
                    session.PlaybackFailed = false;
                    session.PlaybackRetries = 0;
                    session.ResumePosition = TimeSpan.Zero;
                    if (!string.IsNullOrWhiteSpace(nlt.YoutubeVideoId))
                    {
                        Console.WriteLine($"Playing {nlt.FinalTitle} ({nlt.YoutubeVideoId}) on guild {serverId}, itag {YoutubeController.GetItag(nlt.Track.Identifier)}.");
                    }

                    await player.PlayAsync(nlt.Track);

                    if (session.Queue.Count > 0 && ReferenceEquals(session.Queue.First!.Value, queuedTrack))
                    {
                        session.Queue.RemoveFirst();
                    }

                    EnsurePlaybackWatcher(player, serverId, channelId);
                    TriggerPrefetch(player, serverId, channelId);
                    return;
                }

                if ((session.RadioMode || session.ArtistRadioMode) && player.CurrentTrack is null)
                {
                    EnsurePlaybackWatcher(player, serverId, channelId);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error playing track: " + JsonSerializer.Serialize(session.Queue.FirstOrDefault()) + ex);
            }
            finally
            {
                if (perServerSession.TryGetValue(serverId, out var currentSession) && ReferenceEquals(currentSession, session))
                {
                    currentSession.IsStartingPlayback = false;
                }
            }
        }

        private void TriggerPrefetch(QueuedLavalinkPlayer player, ulong serverId, ulong channelId)
        {
            if (!perServerSession.TryGetValue(serverId, out var session))
                return;

            try
            {
                session.PrefetchCts?.Cancel();
                session.PrefetchCts?.Dispose();
            }
            catch { }

            session.PrefetchCts = new CancellationTokenSource();
            var token = session.PrefetchCts.Token;
            session.PrefetchedNextTrack = null;

            session.PrefetchTask = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(1500, token);
                    if (token.IsCancellationRequested) return;

                    if (!perServerSession.TryGetValue(serverId, out var currentSession) || !ReferenceEquals(currentSession, session))
                        return;

                    NewLavalinkTrack? nextToPrefetch = null;

                    if (session.Queue.Count > 0)
                    {
                        var queuedTrack = session.Queue.First!.Value;
                        if (queuedTrack.Track is null)
                        {
                            nextToPrefetch = queuedTrack;
                            if (RegexUtils.matchSpotifySongUrl(nextToPrefetch.Url))
                            {
                                var tuple = await LavalinkController.loadLavalinkTrack(Program.AudioService, nextToPrefetch.Url, true, session.Queue.Count);
                                if (tuple.Item1.Count > 0)
                                {
                                    nextToPrefetch = tuple.Item1[0];
                                    if (session.Queue.Count > 0 && ReferenceEquals(session.Queue.First!.Value, queuedTrack))
                                    {
                                        session.Queue.First!.Value = nextToPrefetch;
                                    }
                                }
                            }
                        }
                    }
                    else if (session.ArtistRadioMode)
                    {
                        nextToPrefetch = await LavalinkController.getNextArtistRadioTrackFromPool(Program.AudioService, session);
                    }
                    else if (session.RadioMode)
                    {
                        string videoId = session.RadioSeedVideoId ?? "";
                        if (string.IsNullOrWhiteSpace(videoId) && session.LastTrackPlayed is not null && !string.IsNullOrWhiteSpace(session.LastTrackPlayed.YoutubeVideoId))
                        {
                            videoId = session.LastTrackPlayed.YoutubeVideoId;
                        }

                        if (!string.IsNullOrWhiteSpace(videoId))
                        {
                            if (session.CurrentRadioHistory is null)
                            {
                                session.CurrentRadioHistory = new Dictionary<string, bool>();
                            }
                            if (!session.CurrentRadioHistory.ContainsKey(videoId))
                            {
                                session.CurrentRadioHistory.Add(videoId, true);
                            }

                            nextToPrefetch = await LavalinkController.getNextRadioTrack(Program.AudioService, videoId, session.CurrentRadioHistory);
                        }
                    }

                    if (nextToPrefetch is null || token.IsCancellationRequested)
                        return;

                    if (nextToPrefetch.Track is null && !string.IsNullOrWhiteSpace(nextToPrefetch.Url))
                    {
                        string realAudioURL = await YoutubeController.getAudioRealUrl(nextToPrefetch.Url);
                        if (!string.IsNullOrWhiteSpace(realAudioURL) && !token.IsCancellationRequested)
                        {
                            nextToPrefetch.Track = await LavalinkController.loadLavalinkTrack(realAudioURL, Program.AudioService, TrackSearchMode.None);
                        }
                    }

                    if (token.IsCancellationRequested) return;

                    if (nextToPrefetch.Track is not null)
                    {
                        session.PrefetchedNextTrack = nextToPrefetch;
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Console.WriteLine($"Prefetch error on server {serverId}: {ex.Message}");
                }
            }, token);
        }

        private Task HandleTrackException(object? sender, TrackExceptionEventArgs e)
        {
            ulong serverId = e.Player.GuildId;
            if (perServerSession.TryGetValue(serverId, out var session) &&
                ReferenceEquals(GetPlayer(serverId), e.Player) && !session.IsPlayingJoinAudio &&
                !session.IsSkipped && !string.IsNullOrWhiteSpace(session.LastTrackPlayed?.YoutubeVideoId) &&
                session.LastTrackPlayed.Track?.Identifier == e.Track.Identifier)
            {
                session.ResumePosition = e.Player.Position?.Position ?? session.ResumePosition;
                session.PlaybackFailed = true;
                Console.WriteLine($"Playback failed on guild {serverId} for {session.LastTrackPlayed.YoutubeVideoId} at {session.ResumePosition}.");
            }

            return Task.CompletedTask;
        }

        private async Task<bool> TryResumePlayback(QueuedLavalinkPlayer player, ulong serverId, LavalinkVoiceSession session)
        {
            var lastTrack = session.LastTrackPlayed;
            if (lastTrack is null || lastTrack.Track is null)
                return false;

            bool CanResume()
            {
                return !session.IsSkipped && player.CurrentTrack is null &&
                    ReferenceEquals(GetPlayer(serverId), player) &&
                    perServerSession.TryGetValue(serverId, out var currentSession) &&
                    ReferenceEquals(currentSession, session) && ReferenceEquals(session.LastTrackPlayed, lastTrack);
            }

            session.IsStartingPlayback = true;
            try
            {
                while (session.PlaybackRetries < MaxPlaybackRetries && CanResume())
                {
                    session.PlaybackRetries++;
                    try
                    {
                        bool preferAlternative = session.PlaybackRetries == MaxPlaybackRetries;
                        string realAudioURL = await YoutubeController.getAudioRealUrl(lastTrack.Url, preferAlternative);
                        if (!CanResume())
                            return false;

                        var track = await LavalinkController.loadLavalinkTrack(realAudioURL, Program.AudioService, TrackSearchMode.None);
                        if (track is null)
                            continue;

                        if (!CanResume())
                            return false;

                        var position = track.IsSeekable ? session.ResumePosition : TimeSpan.Zero;
                        lastTrack.Track = track;
                        session.PlaybackFailed = false;
                        Console.WriteLine($"Retry {session.PlaybackRetries}/{MaxPlaybackRetries} on guild {serverId} for {lastTrack.YoutubeVideoId} at {position}, itag {YoutubeController.GetItag(realAudioURL)}.");
                        await player.PlayAsync(track, new TrackPlayProperties { StartPosition = position });
                        return true;
                    }
                    catch (Exception ex)
                    {
                        session.PlaybackFailed = true;
                        Console.WriteLine($"Playback retry failed on guild {serverId} for {lastTrack.YoutubeVideoId}: {ex.GetType().Name}");
                    }
                }

                return false;
            }
            finally
            {
                session.IsStartingPlayback = false;
            }
        }

        private void EnsurePlaybackWatcher(QueuedLavalinkPlayer player, ulong serverId, ulong channelId)
        {
            if (playbackWatchers.TryGetValue(serverId, out var currentTask) && !currentTask.IsCompleted)
            {
                return;
            }

            playbackWatchers[serverId] = Task.Run(() => WatchPlaybackAsync(player, serverId, channelId));
        }

        private async Task WatchPlaybackAsync(QueuedLavalinkPlayer player, ulong serverId, ulong channelId)
        {
            try
            {
                await Task.Delay(500);

                if (!perServerSession.TryGetValue(serverId, out var session))
                {
                    return;
                }

                while (perServerSession.TryGetValue(serverId, out var currentSession) && ReferenceEquals(currentSession, session) && activePlayers.TryGetValue(serverId, out var currentPlayer) && ReferenceEquals(currentPlayer, player))
                {
                    while (perServerSession.TryGetValue(serverId, out currentSession) && ReferenceEquals(currentSession, session) && activePlayers.TryGetValue(serverId, out currentPlayer) && ReferenceEquals(currentPlayer, player) && (player.CurrentTrack is not null || session.IsPaused))
                    {
                        if (!session.PlaybackFailed && player.Position is { } position)
                        {
                            session.ResumePosition = position.Position;
                        }

                        await Task.Delay(500);
                    }

                    if (!perServerSession.TryGetValue(serverId, out currentSession) || !ReferenceEquals(currentSession, session))
                    {
                        return;
                    }

                    if (!activePlayers.TryGetValue(serverId, out currentPlayer) || !ReferenceEquals(currentPlayer, player))
                    {
                        return;
                    }

                    if (session.HeavyOperationOngoing)
                    {
                        await Task.Delay(250);
                        continue;
                    }

                    if (player.CurrentTrack is null)
                    {
                        await OnPlaybackFinished(player, serverId, channelId);
                    }

                    await Task.Delay(250);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Playback watcher error on guild {serverId}: {ex}");
            }
            finally
            {
                playbackWatchers.Remove(serverId);
            }
        }

        private async Task OnPlaybackFinished(QueuedLavalinkPlayer player, ulong serverId, ulong channelId)
        {
            if (!perServerSession.TryGetValue(serverId, out var session))
            {
                return;
            }

            if (session.IsStartingPlayback)
            {
                return;
            }

            bool failed = session.PlaybackFailed;
            if (failed)
            {
                if (await TryResumePlayback(player, serverId, session))
                    return;

                if (!perServerSession.TryGetValue(serverId, out var current) || !ReferenceEquals(current, session) ||
                    !ReferenceEquals(GetPlayer(serverId), player) || player.CurrentTrack is not null)
                    return;

                session.PlaybackFailed = false;
            }

            session.IsPlayingJoinAudio = false;

            if (session.Loop && !failed && !session.IsSkipped)
            {
                if (session.LastTrackPlayed is null)
                {
                    return;
                }

                session.Queue.AddFirst(new NewLavalinkTrack(session.LastTrackPlayed));
                await PlayNextTrack(player, serverId, session.CallerTextChannelId, false);
            }
            else if (session.Queue.Count > 0)
            {
                await PlayNextTrack(player, serverId, session.CallerTextChannelId, false);
            }
            else if (session.RadioMode || session.ArtistRadioMode)
            {
                if (session.CurrentRadioHistory is null)
                {
                    session.CurrentRadioHistory = new Dictionary<string, bool>();
                }

                if (session.PrefetchTask is not null && !session.PrefetchTask.IsCompleted)
                {
                    try
                    {
                        await session.PrefetchTask.WaitAsync(TimeSpan.FromSeconds(3));
                    }
                    catch { }
                }

                if (session.PrefetchedNextTrack is not null)
                {
                    var prefetched = session.PrefetchedNextTrack;
                    session.PrefetchedNextTrack = null;

                    if (!string.IsNullOrWhiteSpace(prefetched.YoutubeVideoId))
                    {
                        if (!session.CurrentRadioHistory.ContainsKey(prefetched.YoutubeVideoId))
                        {
                            session.CurrentRadioHistory.Add(prefetched.YoutubeVideoId, true);
                        }
                    }

                    session.Queue.AddLast(prefetched);
                    await PlayNextTrack(player, serverId, session.CallerTextChannelId, false);
                    return;
                }

                string videoId = session.RadioSeedVideoId ?? "";

                if (string.IsNullOrWhiteSpace(videoId) && session.LastTrackPlayed is not null && !string.IsNullOrWhiteSpace(session.LastTrackPlayed.YoutubeVideoId))
                {
                    videoId = session.LastTrackPlayed.YoutubeVideoId;
                }

                if (string.IsNullOrWhiteSpace(videoId) && session.LastTrackPlayed is not null)
                {
                    string seedUrl = await YoutubeMusicController.getYoutubeMusicUrlFromQuery(session.LastTrackPlayed.FinalTitle);

                    if (!perServerSession.TryGetValue(serverId, out var currentSession) || !ReferenceEquals(currentSession, session))
                    {
                        return;
                    }

                    if (!string.IsNullOrWhiteSpace(seedUrl))
                    {
                        YoutubeVideo seedVideo = await YoutubeController.getVideoInfo(seedUrl);

                        if (!perServerSession.TryGetValue(serverId, out currentSession) || !ReferenceEquals(currentSession, session))
                        {
                            return;
                        }

                        if (seedVideo is not null)
                        {
                            videoId = seedVideo.Id;
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(videoId))
                {
                    Console.WriteLine($"Unable to resolve radio seed on guild {serverId}.");
                    await player.DisconnectAsync();
                    CleanupSession(serverId);
                    return;
                }

                session.RadioSeedVideoId = videoId;
                if (!session.CurrentRadioHistory.ContainsKey(videoId))
                {
                    session.CurrentRadioHistory.Add(videoId, true);
                }

                NewLavalinkTrack? result = null;
                const int maxRadioRetries = 3;

                for (int x = 0; x < maxRadioRetries && result is null; x++)
                {
                    if (session.RadioMode)
                    {
                        result = await LavalinkController.getNextRadioTrack(Program.AudioService, videoId, session.CurrentRadioHistory);
                    }
                    else if (session.ArtistRadioMode)
                    {
                        result = await LavalinkController.getNextArtistRadioTrackFromPool(Program.AudioService, session);
                        if (result is null && !string.IsNullOrWhiteSpace(session.ArtistRadioArtistId))
                        {
                            result = await LavalinkController.getNextArtistRadioTrack(Program.AudioService, videoId, session.ArtistRadioArtistId, session.CurrentRadioHistory);
                        }
                    }

                    if (!perServerSession.TryGetValue(serverId, out var currentSession) || !ReferenceEquals(currentSession, session))
                    {
                        return;
                    }

                    if (result is not null && (string.IsNullOrWhiteSpace(result.Url) || string.IsNullOrWhiteSpace(result.YoutubeVideoId) || session.CurrentRadioHistory.ContainsKey(result.YoutubeVideoId)))
                    {
                        result = null;
                    }

                    if (result is null && x < maxRadioRetries - 1)
                    {
                        await Task.Delay(500);
                    }
                }

                if (result is null)
                {
                    Console.WriteLine($"Unable to get a valid radio track on guild {serverId} after {maxRadioRetries} retries.");
                    await player.DisconnectAsync();
                    CleanupSession(serverId);
                    return;
                }

                session.Queue.AddLast(result);
                session.CurrentRadioHistory.Add(result.YoutubeVideoId, true);
                await PlayNextTrack(player, serverId, session.CallerTextChannelId, false);
            }
            else if (!session.HeavyOperationOngoing)
            {
                await player.DisconnectAsync();
                CleanupSession(serverId);
            }
        }

        [Command("pause")]
        public async Task PauseCommand(CommandContext ctx)
        {
            if (AreBotAndCallerInTheSameChannel(ctx))
            {
                await Pause(ctx.Client, ctx.Guild.Id, ctx.Channel.Id);
            }
        }

        private async Task Pause(DiscordClient client, ulong serverId, ulong channelId)
        {
            var player = GetPlayer(serverId);
            var channel = await client.GetChannelAsync(channelId);

            if (player is null)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.GET_LAVALINK_CONNECTION_ERROR)));
                return;
            }

            if (player.CurrentTrack is null)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.NO_AUDIO_PLAYING)));
                return;
            }

            perServerSession[serverId].IsPaused = true;
            await player.PauseAsync();

            await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.PAUSED)));
        }

        [Command("radio")]
        public async Task SwitchRadioCommand(CommandContext ctx)
        {
            if (!AreBotAndCallerInTheSameChannel(ctx))
            {
                return;
            }

            ulong serverId = ctx.Guild.Id;
            DiscordChannel channel = ctx.Channel;
            var player = GetPlayer(serverId);

            if (player is null)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.GET_LAVALINK_CONNECTION_ERROR)));
                return;
            }

            if (!isSpotifyEnabled())
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.NO_SPOTIFY_CREDENTIALS)));
                return;
            }

            if (perServerSession[serverId].Loop)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.LOOP_IS_ENABLED)));
                return;
            }

            if (perServerSession[serverId].RadioMode)
            {
                perServerSession[serverId].CurrentRadioHistory!.Clear();
                perServerSession[serverId].RadioSeedVideoId = null;
                perServerSession[serverId].RadioMode = false;
                perServerSession[serverId].PrefetchedNextTrack = null;
                try
                {
                    perServerSession[serverId].PrefetchCts?.Cancel();
                    perServerSession[serverId].PrefetchCts?.Dispose();
                    perServerSession[serverId].PrefetchCts = null;
                }
                catch { }

                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.RADIO_MODE_DISABLED)));
                return;
            }

            if (player.CurrentTrack is null)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.NO_AUDIO_PLAYING)));
                return;
            }

            if (perServerSession[serverId].Queue.Count > 0)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.QUEUE_MUST_BE_EMPTY_FOR_RADIO_MODE)));
                return;
            }

            if (perServerSession[serverId].ArtistRadioMode)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.ARTIST_RADIO_MODE_ENABLED)));
                return;
            }

            perServerSession[serverId].RadioSeedVideoId = perServerSession[serverId].LastTrackPlayed!.YoutubeVideoId;
            perServerSession[serverId].CurrentRadioHistory = new Dictionary<string, bool>();

            if (!string.IsNullOrWhiteSpace(perServerSession[serverId].RadioSeedVideoId))
            {
                perServerSession[serverId].CurrentRadioHistory!.Add(perServerSession[serverId].RadioSeedVideoId!, true);
            }

            perServerSession[serverId].RadioMode = true;

            await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.RADIO_MODE_ENABLED)));
            TriggerPrefetch(player, serverId, channel.Id);
        }

        [Command("resume")]
        public async Task ResumeCommand(CommandContext ctx)
        {
            if (AreBotAndCallerInTheSameChannel(ctx))
            {
                await Resume(ctx.Client, ctx.Guild.Id, ctx.Channel.Id);
            }
        }

        private async Task Resume(DiscordClient client, ulong serverId, ulong channelId)
        {
            var player = GetPlayer(serverId);
            var channel = await client.GetChannelAsync(channelId);

            if (player is null)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.GET_LAVALINK_CONNECTION_ERROR)));
                return;
            }

            if (player.CurrentTrack is null)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.NO_AUDIO_PLAYING)));
                return;
            }

            if (perServerSession[serverId].IsPaused)
            {
                await player.ResumeAsync();
                perServerSession[serverId].IsPaused = false;

                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.RESUMED)));
            }
        }

        private bool AreBotAndCallerInTheSameChannel(CommandContext ctx)
        {
            if (ctx.Member?.VoiceState is null)
            {
                return false;
            }

            var player = GetPlayer(ctx.Guild.Id);
            return player is not null && player.VoiceChannelId == ctx.Member.VoiceState.Channel.Id;
        }

        [Command("queue")]
        public async Task QueueCommand(CommandContext ctx, [RemainingText] string pageStr)
        {
            if (!AreBotAndCallerInTheSameChannel(ctx))
            {
                return;
            }

            int page = 1;
            if (int.TryParse(pageStr, out int parsedPage) && parsedPage > 0)
            {
                page = parsedPage;
            }

            await Queue(ctx.Client, ctx.Guild.Id, ctx.Channel.Id, page);
        }

        private async Task Queue(DiscordClient client, ulong serverId, ulong channelId, int page)
        {
            const ushort amountPerPage = 50;
            var channel = await client.GetChannelAsync(channelId);
            var player = GetPlayer(serverId);

            if (player is null)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.GET_LAVALINK_CONNECTION_ERROR)));
                return;
            }

            if (perServerSession[serverId].HeavyOperationOngoing)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.HEAVY_OPERATION_ONGOING)));
                return;
            }

            if (perServerSession[serverId].Queue.Count <= 0)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.NO_ELEMENTS_IN_QUEUE)));
                return;
            }

            int pages = (int)Math.Ceiling((double)perServerSession[serverId].Queue.Count / amountPerPage);
            page = Math.Min(page, pages);

            int x = (page - 1) * amountPerPage;
            int count = Math.Min(perServerSession[serverId].Queue.Count - x, amountPerPage);
            string queueInfo = $"📄 {page}/{pages}\n\n";

            int index = x + 1;
            foreach (NewLavalinkTrack t in perServerSession[serverId].Queue.Skip(x).Take(count))
            {
                queueInfo += $"{index}: {t.FinalTitle}\n";
                index++;
            }

            await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(queueInfo));
        }

        [Command("remove")]
        public async Task RemoveCommand(CommandContext ctx, int position)
        {
            if (!AreBotAndCallerInTheSameChannel(ctx))
            {
                return;
            }

            ulong serverId = ctx.Guild.Id;

            if (perServerSession[serverId].HeavyOperationOngoing)
            {
                await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.HEAVY_OPERATION_ONGOING)));
                return;
            }

            var player = GetPlayer(serverId);
            if (player is null)
            {
                await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.GET_LAVALINK_CONNECTION_ERROR)));
                return;
            }

            DiscordChannel channel = ctx.Channel;

            if (position <= perServerSession[serverId].Queue.Count)
            {
                position--;
                int index = 0;

                foreach (NewLavalinkTrack t in perServerSession[serverId].Queue.ToList())
                {
                    if (position == index)
                    {
                        perServerSession[serverId].Queue.Remove(t);

                        await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.DELETED, t.FinalTitle)));
                        break;
                    }

                    index++;
                }
            }
            else
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.OUT_OF_RANGE_IN_QUEUE)));
            }
        }

        [Command("clear")]
        public async Task ClearCommand(CommandContext ctx)
        {
            if (!AreBotAndCallerInTheSameChannel(ctx))
            {
                return;
            }

            ulong serverId = ctx.Guild.Id;

            if (perServerSession[serverId].HeavyOperationOngoing)
            {
                await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.HEAVY_OPERATION_ONGOING)));
                return;
            }

            var player = GetPlayer(serverId);
            if (player is null)
            {
                await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.GET_LAVALINK_CONNECTION_ERROR)));
                return;
            }

            perServerSession[serverId].Queue.Clear();

            await ctx.Channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.CLEARED)));
        }

        [Command("fmradio")]
        public async Task FmRadioCommand(CommandContext ctx, [RemainingText] string query)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.EMPTY_FMRADIO_QUERY)));
                return;
            }

            if (ctx.Member?.VoiceState is null)
            {
                await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.NOT_IN_A_VOICE_CHANNEL)));
                return;
            }

            var results = await RadioBrowserController.SearchStationsByNameAsync(query);

            if (results.Count == 0)
            {
                await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.NO_RADIOS_FOUND_FOR_SEARCH, query)));
                return;
            }

            if(!perServerSession.ContainsKey(ctx.Guild.Id))
            {
                perServerSession[ctx.Guild.Id] = new LavalinkVoiceSession
                {
                    RadioSelectionCommandContext = ctx,
                    CallerTextChannelId = ctx.Channel.Id
                };
            }

            string customId = $"fmradio_select:{Guid.NewGuid():N}";

            fmRadioSelections[customId] = new FmRadioSelectionSession
            {
                UserId = ctx.User.Id,
                Results = results,
            };

            var options = new List<DiscordSelectComponentOption>();
            for (int x = 0; x < results.Count; x++)
            {
                string name = results[x].Name;
                if(name.Length > 50)
                {
                    name = name.Substring(0, 47) + "...";
                }
                string description = RadioBrowserController.BuildRadioDescription(results[x]);
                if(description.Length > 70)
                {
                    description = description.Substring(0, 67) + "...";
                }
                options.Add(new DiscordSelectComponentOption(name,x.ToString(),description));
            }

            var builder = new DiscordMessageBuilder()
                .AddEmbed(new DiscordEmbedBuilder().WithTitle(messageManager.GetMessage(Message.SELECT_FMRADIO)))
                .AddComponents(new DiscordSelectComponent(
                    customId,
                    messageManager.GetMessage(Message.SELECT_FMRADIO),
                    options,
                    false,
                    1,
                    1));

            await ctx.Channel.SendMessageAsync(builder);
        }

        [Command("skip")]
        public async Task SkipCommand(CommandContext ctx)
        {
            if (AreBotAndCallerInTheSameChannel(ctx))
            {
                await Skip(ctx.Client, ctx.Guild.Id, ctx.Channel.Id);
            }
        }

        private async Task Skip(DiscordClient client, ulong serverId, ulong channelId)
        {
            var player = GetPlayer(serverId);
            var channel = await client.GetChannelAsync(channelId);

            if (player is null)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.GET_LAVALINK_CONNECTION_ERROR)));
                return;
            }

            if (player.CurrentTrack is not null || perServerSession[serverId].PlaybackFailed)
            {
                perServerSession[serverId].IsSkipped = true;
                perServerSession[serverId].IsPaused = false;
                if (player.CurrentTrack is not null)
                    await player.StopAsync();

                if (!perServerSession[serverId].IsPlayingJoinAudio)
                {
                    await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.SKIPPED)));
                }
            }
        }

        [Command("stop")]
        public async Task StopCommand(CommandContext ctx)
        {
            if (AreBotAndCallerInTheSameChannel(ctx))
            {
                await Stop(ctx.Client, ctx.Guild.Id, ctx.Channel.Id);
            }
        }

        private async Task Stop(DiscordClient client, ulong serverId, ulong channelId)
        {
            var player = GetPlayer(serverId);
            DiscordChannel channel = await client.GetChannelAsync(channelId);

            if (player is null)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.GET_LAVALINK_CONNECTION_ERROR)));
                return;
            }

            if (perServerSession[serverId].HeavyOperationOngoing)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.HEAVY_OPERATION_ONGOING)));
                return;
            }

            await DisconnectFromVoiceChannel(player, channel, serverId);
        }

        [Command("shuffle")]
        public async Task ShuffleCommand(CommandContext ctx)
        {
            if (AreBotAndCallerInTheSameChannel(ctx))
            {
                await Shuffle(ctx.Client, ctx.Guild.Id, ctx.Channel.Id);
            }
        }

        private async Task Shuffle(DiscordClient client, ulong serverId, ulong channelId)
        {
            var player = GetPlayer(serverId);
            var channel = await client.GetChannelAsync(channelId);

            if (perServerSession[serverId].HeavyOperationOngoing)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.HEAVY_OPERATION_ONGOING)));
                return;
            }

            if (player is null)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.GET_LAVALINK_CONNECTION_ERROR)));
                return;
            }

            if (perServerSession[serverId].Queue.Count <= 0)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.NO_ELEMENTS_IN_QUEUE)));
                return;
            }

            Random r = new();
            NewLavalinkTrack[] newLavalinkTracks = perServerSession[serverId].Queue.ToArray();

            r.Shuffle(newLavalinkTracks);
            perServerSession[serverId].Queue.Clear();

            foreach (NewLavalinkTrack t in newLavalinkTracks)
            {
                perServerSession[serverId].Queue.AddLast(t);
            }

            await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.SHUFFLED)));
        }

        [Command("move")]
        public async Task MoveCommand(CommandContext ctx, int fromPosition, int toPosition)
        {
            if (AreBotAndCallerInTheSameChannel(ctx))
            {
                await Move(ctx.Client, ctx.Guild.Id, ctx.Channel.Id, fromPosition, toPosition);
            }
        }

        private async Task Move(DiscordClient client, ulong serverId, ulong channelId, int fromPosition, int toPosition)
        {
            var player = GetPlayer(serverId);
            var channel = await client.GetChannelAsync(channelId);

            if (player is null)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.GET_LAVALINK_CONNECTION_ERROR)));
                return;
            }

            if (perServerSession[serverId].HeavyOperationOngoing)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.HEAVY_OPERATION_ONGOING)));
                return;
            }

            if (perServerSession[serverId].Queue.Count <= 0)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.NO_ELEMENTS_IN_QUEUE)));
                return;
            }

            if (fromPosition < 1 || fromPosition > perServerSession[serverId].Queue.Count ||toPosition < 1 || toPosition > perServerSession[serverId].Queue.Count)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.OUT_OF_RANGE_IN_QUEUE)));
                return;
            }

            if (fromPosition == toPosition)
            {
                return;
            }

            List<NewLavalinkTrack> queueList = perServerSession[serverId].Queue.ToList();
            NewLavalinkTrack movedTrack = queueList[fromPosition - 1];

            queueList.RemoveAt(fromPosition - 1);
            queueList.Insert(toPosition - 1, movedTrack);

            perServerSession[serverId].Queue.Clear();

            foreach (NewLavalinkTrack track in queueList)
            {
                perServerSession[serverId].Queue.AddLast(track);
            }

            await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.MOVED_IN_QUEUE, movedTrack.FinalTitle, fromPosition, toPosition)));
        }

        [Command("repeat")]
        public async Task RepeatCommand(CommandContext ctx, [RemainingText] string repetitionsStr)
        {
            if (!AreBotAndCallerInTheSameChannel(ctx))
            {
                return;
            }

            ulong serverId = ctx.Guild.Id;

            if (perServerSession[serverId].ArtistRadioMode)
            {
                await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.ARTIST_RADIO_MODE_ENABLED)));
                return;
            }

            if (perServerSession[serverId].RadioMode)
            {
                await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.RADIO_MODE_IS_ENABLED)));
                return;
            }

            int repetitions = 1;
            if (int.TryParse(repetitionsStr, out int parsedRepetitions) && parsedRepetitions > 0)
            {
                repetitions = parsedRepetitions;
            }

            if (botParams.perServerQueueLimit < repetitions + perServerSession[serverId].Queue.Count)
            {
                await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.OUT_OF_RANGE_IN_QUEUE)));
                return;
            }

            if (perServerSession[serverId].HeavyOperationOngoing)
            {
                await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.HEAVY_OPERATION_ONGOING)));
                return;
            }

            var player = GetPlayer(serverId);
            if (player is null)
            {
                await ctx.RespondAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.GET_LAVALINK_CONNECTION_ERROR)));
                return;
            }

            if (player.CurrentTrack is not null)
            {
                for (int i = 0; i < repetitions; i++)
                {
                    perServerSession[serverId].Queue.AddFirst(new NewLavalinkTrack(perServerSession[serverId].LastTrackPlayed!));
                }

                await ctx.Channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.REPEATED, repetitions.ToString().Trim())));
            }
        }

        [Command("reverse")]
        public async Task ReverseCommand(CommandContext ctx)
        {
            if (AreBotAndCallerInTheSameChannel(ctx))
            {
                await Reverse(ctx.Client, ctx.Guild.Id, ctx.Channel.Id);
            }
        }

        private async Task Reverse(DiscordClient client, ulong serverId, ulong channelId)
        {
            var player = GetPlayer(serverId);
            var channel = await client.GetChannelAsync(channelId);

            if (player is null)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.GET_LAVALINK_CONNECTION_ERROR)));
                return;
            }

            if (perServerSession[serverId].HeavyOperationOngoing)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.HEAVY_OPERATION_ONGOING)));
                return;
            }

            if (perServerSession[serverId].Queue.Count <= 0)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.NO_ELEMENTS_IN_QUEUE)));
                return;
            }

            List<NewLavalinkTrack> queueList = perServerSession[serverId].Queue.ToList();
            queueList.Reverse();

            perServerSession[serverId].Queue.Clear();

            foreach (NewLavalinkTrack track in queueList)
            {
                perServerSession[serverId].Queue.AddLast(track);
            }

            await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.QUEUE_REVERSED)));
        }

        [Command("loop")]
        public async Task LoopCommand(CommandContext ctx)
        {
            if (AreBotAndCallerInTheSameChannel(ctx))
            {
                await Loop(ctx.Client, ctx.Guild.Id, ctx.Channel.Id);
            }
        }

        private async Task Loop(DiscordClient client, ulong serverId, ulong channelId)
        {
            var player = GetPlayer(serverId);
            var channel = await client.GetChannelAsync(channelId);

            if (player is null)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.GET_LAVALINK_CONNECTION_ERROR)));
                return;
            }

            if (perServerSession[serverId].HeavyOperationOngoing)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.HEAVY_OPERATION_ONGOING)));
                return;
            }

            if (player.CurrentTrack is null)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.NO_AUDIO_PLAYING)));
                return;
            }

            if (perServerSession[serverId].ArtistRadioMode)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.ARTIST_RADIO_MODE_ENABLED)));
                return;
            }

            if (perServerSession[serverId].RadioMode)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.RADIO_MODE_IS_ENABLED)));
                return;
            }

            perServerSession[serverId].Loop = !perServerSession[serverId].Loop;

            if (perServerSession[serverId].Loop)
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.LOOP)));
            else
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.LOOP_DISABLED)));
        }


        [Command("volume")]
        public async Task VolumeCommand(CommandContext ctx, int volume)
        {
            if (AreBotAndCallerInTheSameChannel(ctx))
            {
                await Volume(ctx.Client, ctx.Guild.Id, ctx.Channel.Id, volume);
            }
        }

        private async Task Volume(DiscordClient client, ulong serverId, ulong channelId, int volume)
        {
            var player = GetPlayer(serverId);
            var channel = await client.GetChannelAsync(channelId);

            if (player is null)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.GET_LAVALINK_CONNECTION_ERROR)));
                return;
            }

            if (perServerSession[serverId].HeavyOperationOngoing)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.HEAVY_OPERATION_ONGOING)));
                return;
            }

            if (player.CurrentTrack is null)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.NO_AUDIO_PLAYING)));
                return;
            }

            if (volume < MinVolume || volume > MaxVolume)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.VOLUME_OUT_OF_RANGE, MinVolume, MaxVolume)));
                return;
            }

            await ApplyVolume(player, serverId, volume);

            await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.VOLUME_SET, volume)));
        }

        private async Task AdjustVolume(DiscordClient client, ulong serverId, ulong channelId, int delta)
        {
            var player = GetPlayer(serverId);
            var channel = await client.GetChannelAsync(channelId);

            if (player is null)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.GET_LAVALINK_CONNECTION_ERROR)));
                return;
            }

            if (perServerSession[serverId].HeavyOperationOngoing)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.HEAVY_OPERATION_ONGOING)));
                return;
            }

            if (player.CurrentTrack is null)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.NO_AUDIO_PLAYING)));
                return;
            }

            int currentVolume = perServerSession[serverId].Volume;
            int newVolume = Math.Clamp(currentVolume + delta, MinVolume, MaxVolume);

            if (newVolume == currentVolume)
            {
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.VOLUME_ALREADY_AT, currentVolume)));
                return;
            }

            await ApplyVolume(player, serverId, newVolume);

            await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.VOLUME_SET, newVolume)));
        }

        private async Task ApplyVolume(QueuedLavalinkPlayer player, ulong serverId, int volume)
        {
            volume = Math.Clamp(volume, MinVolume, MaxVolume);
            float newVolume = volume / 100f;
            perServerSession[serverId].Volume = volume;

            await player.SetVolumeAsync(newVolume);
        }



        private void CleanupSession(ulong serverId)
        {
            if (perServerSession.ContainsKey(serverId))
            {
                try
                {
                    perServerSession[serverId].PrefetchCts?.Cancel();
                    perServerSession[serverId].PrefetchCts?.Dispose();
                }
                catch { }

                perServerSession[serverId].Queue.Clear();
                perServerSession[serverId].ArtistRadioTrackPool.Clear();
                perServerSession[serverId].PlayedArtistTracks.Clear();
                perServerSession[serverId].ExistingArtistTrackTitles.Clear();
                perServerSession[serverId].PrefetchedNextTrack = null;
                perServerSession[serverId].RadioMode = false;
                perServerSession[serverId].ArtistRadioMode = false;
                perServerSession.Remove(serverId);
            }

            activePlayers.Remove(serverId);
            playbackWatchers.Remove(serverId);
        }

        private async Task DisconnectFromVoiceChannel(QueuedLavalinkPlayer player, DiscordChannel channel, ulong serverId)
        {
            if (perServerSession.TryGetValue(serverId, out var session))
                session.IsSkipped = true;

            await player.DisconnectAsync();
            CleanupSession(serverId);

            await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.STOPPED)));
        }

        private async Task HandlePauseButton(DiscordClient client, ComponentInteractionCreateEventArgs e)
        {
            ulong serverId = e.Guild.Id;

            if (perServerSession.ContainsKey(serverId))
            {
                if (perServerSession[serverId].IsPaused)
                {
                    await Resume(client, serverId, e.Channel.Id);
                }
                else
                {
                    await Pause(client, serverId, e.Channel.Id);
                }
            }

            await e.Interaction.CreateResponseAsync(InteractionResponseType.DeferredMessageUpdate);
        }

        private async Task HandleSkipButton(DiscordClient client, ComponentInteractionCreateEventArgs e)
        {
            ulong serverId = e.Guild.Id;

            if (perServerSession.ContainsKey(serverId))
            {
                await Skip(client, serverId, e.Channel.Id);
            }

            await e.Interaction.CreateResponseAsync(InteractionResponseType.DeferredMessageUpdate);
        }

        private async Task HandleStopButton(DiscordClient client, ComponentInteractionCreateEventArgs e)
        {
            ulong serverId = e.Guild.Id;

            if (perServerSession.ContainsKey(serverId))
            {
                await Stop(client, serverId, e.Channel.Id);
            }

            await e.Interaction.CreateResponseAsync(InteractionResponseType.DeferredMessageUpdate);
        }

        private async Task HandleLoopButton(DiscordClient client, ComponentInteractionCreateEventArgs e)
        {
            ulong serverId = e.Guild.Id;

            if (perServerSession.ContainsKey(serverId))
            {
                await Loop(client, serverId, e.Channel.Id);
            }

            await e.Interaction.CreateResponseAsync(InteractionResponseType.DeferredMessageUpdate);
        }

        private async Task HandleQueueButton(DiscordClient client, ComponentInteractionCreateEventArgs e)
        {
            ulong serverId = e.Guild.Id;

            if (perServerSession.ContainsKey(serverId))
            {
                await Queue(client, serverId, e.Channel.Id, 1);
            }

            await e.Interaction.CreateResponseAsync(InteractionResponseType.DeferredMessageUpdate);
        }

        private async Task HandleShuffleButton(DiscordClient client, ComponentInteractionCreateEventArgs e)
        {
            ulong serverId = e.Guild.Id;

            if (perServerSession.ContainsKey(serverId))
            {
                await Shuffle(client, serverId, e.Channel.Id);
            }

            await e.Interaction.CreateResponseAsync(InteractionResponseType.DeferredMessageUpdate);
        }

        private async Task HandleVolumeDownButton(DiscordClient client, ComponentInteractionCreateEventArgs e)
        {
            ulong serverId = e.Guild.Id;

            if (perServerSession.ContainsKey(serverId))
            {
                await AdjustVolume(client, serverId, e.Channel.Id, -VolumeStep);
            }

            await e.Interaction.CreateResponseAsync(InteractionResponseType.DeferredMessageUpdate);
        }

        private async Task HandleVolumeUpButton(DiscordClient client, ComponentInteractionCreateEventArgs e)
        {
            ulong serverId = e.Guild.Id;

            if (perServerSession.ContainsKey(serverId))
            {
                await AdjustVolume(client, serverId, e.Channel.Id, VolumeStep);
            }

            await e.Interaction.CreateResponseAsync(InteractionResponseType.DeferredMessageUpdate);
        }

        private async Task HandleFmRadioSelect(DiscordClient client, ComponentInteractionCreateEventArgs e)
        {
            if (!fmRadioSelections.TryGetValue(e.Id, out var session))
            {
                await e.Interaction.CreateResponseAsync(InteractionResponseType.ChannelMessageWithSource,
                    new DiscordInteractionResponseBuilder()
                        .AsEphemeral(true)
                        .AddEmbed(CustomEmbedBuilder.CreateEmbed(
                            messageManager.GetMessage(Message.FMRADIO_SELECTION_EXPIRED))));
                return;
            }

            if (session.UserId != e.User.Id)
            {
                await e.Interaction.CreateResponseAsync(InteractionResponseType.ChannelMessageWithSource,
                    new DiscordInteractionResponseBuilder()
                        .AsEphemeral(true)
                        .AddEmbed(CustomEmbedBuilder.CreateEmbed(
                            messageManager.GetMessage(Message.FMRADIO_SELECTION_NOT_FOR_YOU))));
                return;
            }

            if (!int.TryParse(e.Values.FirstOrDefault(), out int index) || index < 0 || index >= session.Results.Count)
            {
                await e.Interaction.CreateResponseAsync(InteractionResponseType.ChannelMessageWithSource,
                    new DiscordInteractionResponseBuilder()
                        .AsEphemeral(true)
                        .AddEmbed(CustomEmbedBuilder.CreateEmbed(
                            messageManager.GetMessage(Message.FMRADIO_SELECTION_EXPIRED))));
                return;
            }

            var station = session.Results[index];
            fmRadioSelections.Remove(e.Id);

            await e.Interaction.CreateResponseAsync(InteractionResponseType.DeferredMessageUpdate);

            string streamUrl = RadioBrowserController.GetPlayableUrl(station);

            if(!string.IsNullOrEmpty(streamUrl))
            {
                Tuple<List<NewLavalinkTrack>, bool> tuple;
                perServerSession[e.Guild.Id].HeavyOperationOngoing = true;
                try
                {
                    tuple = await LavalinkController.loadLavalinkTrack(Program.AudioService, streamUrl, false, perServerSession[e.Guild.Id].Queue.Count);
                }
                finally
                {
                    perServerSession[e.Guild.Id].HeavyOperationOngoing = false;
                }

                if (tuple.Item2)
                {
                    await e.Channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.QUEUE_LIMIT_REACHED)));
                    return;
                }
                else
                {
                    if (tuple.Item1.Count == 0)
                    {
                        await e.Channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.NO_TRACKS_FOUND_FOR_SEARCH, streamUrl)));
                    }
                    else
                    {
                        CommandContext recovered = perServerSession[e.Guild.Id].RadioSelectionCommandContext!;
                        if (recovered is not null)
                        {
                            await PlayInternal(recovered, streamUrl, false, true);
                        }
                        else
                        {
                            Console.WriteLine("Error: recovered CommandContext was null after fmradio selection, cannot play stream");
                        }
                    }
                }
            }
            else
            {
                var channel = await client.GetChannelAsync(e.Channel.Id);
                await channel.SendMessageAsync(CustomEmbedBuilder.CreateEmbed(messageManager.GetMessage(Message.RADIO_STREAM_UNAVAILABLE)));
            }
        }




    }
}