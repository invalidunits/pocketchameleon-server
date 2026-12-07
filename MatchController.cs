using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WarButBetterBackend;

namespace PocketChamelion
{
    [ApiController]
    [Authorize]
    [Route("match")]
    public class MatchmakingController(ILogger<MatchmakingController> logger, ILogger<ClientSession> clientLogger) : ControllerBase
    {

        /// <summary>Matches by join code (always stored normalized, see <see cref="MatchCode"/>).</summary>
        private static readonly Dictionary<string, Match> _matches = [];
        public Dictionary<string, Match> Matches => _matches;

        /// <summary>Finds a match by a code as the player typed it.</summary>
        private static Match? FindMatch(string? code)
        {
            string? key = MatchCode.Normalize(code);
            if (key is null) return null;
            lock (_matches) return _matches.GetValueOrDefault(key);
        }
        private static readonly Queue<TaskCompletionSource<Match>> WaitingPlayers = [];

        [HttpOptions]
        public IActionResult ListMatches()
        {
            lock (_matches) return Ok(_matches.Keys.ToArray());
        }

        [HttpPost]
        public IActionResult CreateMatch([FromQuery] string? name = null)
        {
            lock (_matches)
            {
                Match match = CreateMatchLocked(name);
                logger.LogInformation("Created match {MatchId} at {CreatedAt} via HTTP POST.", match.Id, match.CreatedAt);
                // JsonResult so the code is sent as a JSON string ("K7M2QX"); Ok(string)
                // would go out as bare text/plain, which the app can't JSON-decode.
                return new JsonResult(match.Id);
            }
        }

        [HttpGet("{matchID}/status")]
        public IActionResult GetMatchStatus(string matchID)
        {
            Match? match = FindMatch(matchID);
            if (match is null)
            {
                return NotFound();
            }

            return Ok(new
            {
                id = match.Id,
                name = match.Name,
                state = match.State,
                connectedPlayers = match.ConnectedPlayerCount,
                spectators = match.SpectatorCount,
                maxPlayers = Match.MaxPlayers,
                createdAt = match.CreatedAt,
                canJoinAsPlayer = match.CanJoinAsPlayer,
                players = match.GetPlayers(),
            });
        }

    
        [HttpGet]
        public async Task<IActionResult> WaitForMatch()
        {
            var waiter = new TaskCompletionSource<Match>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                lock (_matches)
                {
                    if (WaitingPlayers.Count > 0)
                    {
                        var other = WaitingPlayers.Dequeue();
                        Match newMatch = CreateMatchLocked();
                        logger.LogInformation(
                            "Matched two waiting players into match {MatchId}. Remaining queue length: {QueueLength}.",
                            newMatch.Id,
                            WaitingPlayers.Count);
                        other.TrySetResult(newMatch);
                        waiter.TrySetResult(newMatch);
                    }
                    else
                    {
                        WaitingPlayers.Enqueue(waiter);
                        logger.LogInformation("Player queued for matchmaking. Queue length is now {QueueLength}.", WaitingPlayers.Count);
                    }
                }

                Match match = await waiter.Task.WaitAsync(HttpContext.RequestAborted);
                return Ok(new
                {
                    type = "matchFound",
                    id = match.Id,
                    createdAt = match.CreatedAt,
                });
            }
            catch (OperationCanceledException)
            {
                logger.LogInformation("HTTP matchmaking request was canceled.");
                lock (_matches)
                {
                    if (waiter.Task.IsCompleted)
                    {
                        throw;
                    }

                    // Remove canceled waiter if they are still queued.
                    int count = WaitingPlayers.Count;
                    for (int i = 0; i < count; i++)
                    {
                        TaskCompletionSource<Match> item = WaitingPlayers.Dequeue();
                        if (!ReferenceEquals(item, waiter))
                        {
                            WaitingPlayers.Enqueue(item);
                        }
                    }
                }

                return NoContent();
            }
        }

        private Match CreateMatchLocked(string? name = null)
        {
            int i = 0;
            string matchID;
            do
            {
                if (++i == 50) throw new InvalidOperationException("Could not generate a new unique match code");
                matchID = MatchCode.NewCode();
            } while (_matches.ContainsKey(matchID));

            var match = new Match(matchID, name);
            _matches.Add(matchID, match);
            return match;
        }

        [HttpGet("{matchID}")]
        public async Task<IActionResult> Connect(string matchID, [FromQuery] bool spectate)
        {
            Match? match = FindMatch(matchID);

            if (match is null)
            {
                logger.LogWarning("Connection attempt for missing match {MatchId}.", matchID);
                return NotFound();
            }

            if (HttpContext.WebSockets.IsWebSocketRequest)
            {
                logger.LogInformation(
                    "Accepted websocket connect for match {MatchId}. Spectator mode: {Spectate}.",
                    matchID,
                    spectate);
                WebSocket socket = await HttpContext.WebSockets.AcceptWebSocketAsync();
                return await _Connect(socket, match, spectate);
            }
            else
            {
                logger.LogWarning("Rejected non-websocket connect request for match {MatchId}.", matchID);
                return BadRequest("Must be a websocket request");
            }
        }
    

        [NonAction]
        public async Task<IActionResult> _Connect(WebSocket socket, Match match, bool spectate)
        {
            var session = new ClientSession(socket, clientLogger);
            logger.LogInformation(
                "Client session starting for match {MatchId}. Player slot requested: {IsPlayer}.",
                match.Id,
                !spectate);

            int? playerIndex;
            try
            {
                playerIndex = match.AddClient(session, !spectate);
            }
            catch (InvalidOperationException ex)
            {
                // The websocket is already accepted, so report the reason in the close frame
                // rather than as an HTTP status.
                logger.LogWarning("Client session rejected for match {MatchId}: {Reason}", match.Id, ex.Message);
                if (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, ex.Message, CancellationToken.None);
                    // Give the client a moment to acknowledge so it sees the reason.
                    await Task.WhenAny(session.Completion, Task.Delay(TimeSpan.FromSeconds(2)));
                }

                session.Dispose();
                return new EmptyResult();
            }

            try
            {
                byte[] joinedPayload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    type = "joinedMatch",
                    matchId = match.Id,
                    player = playerIndex,
                    spectate,
                }));
                await session.SendAsync(joinedPayload);
                await match.BroadcastLobby();

                await session.Completion;
                logger.LogInformation("Client session completed for match {MatchId}.", match.Id);
            }
            finally
            {
                match.RemoveClient(session);
                session.Dispose();
            }

            return new EmptyResult();
        }

        /// <summary>
        /// Drops finished and abandoned matches so their codes can be reused.
        /// Registered in Program.cs.
        /// </summary>
        public sealed class MatchCleanupService(ILogger<MatchCleanupService> logger) : BackgroundService
        {
            private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(1);
            private static readonly TimeSpan GameEndGrace = TimeSpan.FromMinutes(2);
            private static readonly TimeSpan EmptyMatchExpiry = TimeSpan.FromMinutes(5);

            protected override async Task ExecuteAsync(CancellationToken stoppingToken)
            {
                using var timer = new PeriodicTimer(CleanupInterval);
                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    CleanupMatches();
                }
            }

            private void CleanupMatches()
            {
                var now = DateTimeOffset.UtcNow;
                var toRemove = new List<string>();

                lock (_matches)
                {
                    foreach (var pair in _matches)
                    {
                        Match match = pair.Value;
                        bool gameFinished = match.Game?.IsCompleted == true
                                           && now - match.CreatedAt > GameEndGrace;
                        // Nobody connected (or nobody ever joined) for a while.
                        bool abandoned = match.EmptySince is DateTimeOffset emptySince
                                         && now - emptySince > EmptyMatchExpiry;
                        if (gameFinished || abandoned)
                        {
                            logger.LogDebug(
                                "Scheduling match {MatchId} for cleanup. Finished: {GameFinished}, Abandoned: {Abandoned}.",
                                pair.Key,
                                gameFinished,
                                abandoned);
                            toRemove.Add(pair.Key);
                        }
                    }

                    foreach (string id in toRemove)
                        _matches.Remove(id);
                }

                if (toRemove.Count > 0)
                    logger.LogInformation("Cleaned up {Count} stale match(es).", toRemove.Count);
            }
        }
    }
}
