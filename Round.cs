using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace WarButBetterBackend
{
    /// <summary>
    /// Hide-and-seek round on top of the shared AR scene:
    /// Lobby → Setup (players resolve the shared anchor) → Hiding → Searching →
    /// Finished → Lobby (once every player is back at the lobby screen).
    ///
    /// A game only starts from the lobby, when every player is at the lobby
    /// screen ("startGame"). Clients say when they open and close the AR screen
    /// ("screen"); anyone not in it counts as at the lobby.
    ///
    /// Messages (client → server):
    ///   {"type":"startGame"}          from the lobby: start a game (everyone must be there)
    ///   {"type":"screen","screen"}    "game" when the AR screen opens, "lobby" when it closes
    ///   {"type":"synced","anchorId"}  this device has the match's current cloud anchor
    ///   {"type":"placeObject",...}    while hiding: pick (or move) my spot (see Match.cs)
    ///   {"type":"cancelSpot"}         while hiding, before locking in: drop my spot
    ///   {"type":"doneHiding"}         lock in my spot; needs one picked
    ///   {"type":"find","player"}      while searching: I found this player's object
    ///   {"type":"getRound"}
    /// Server → client:
    ///   {"type":"round","phase","roundNumber","remainingMs","durationMs","synced":[...],
    ///    "doneHiding":[...],"spectating":[...],"atLobby":[...],"found":[{"seeker","players":[...]}],
    ///    "winner","endReason","results":[{"player","name","color","found","reward","winner","spectated"}],
    ///    "minPlayers"}
    ///   {"type":"gameStarted","roundNumber"}  everyone should open the AR screen
    ///   {"type":"playerFound","seeker","player"}
    ///   {"type":"objectRemoved","player"}  (to the sender, after cancelSpot)
    ///
    /// Searching starts once every player has locked in, or when hiding time runs
    /// out: then a picked spot locks in automatically, and a player with no spot
    /// spectates the rest of the round (can't search, can't be found).
    ///
    /// The round ends as soon as one player has found every other player who hid
    /// (that player is the winner, endReason "found"), when searching time runs
    /// out ("time"), or when fewer than two players are left hiding
    /// ("notEnoughHiders"). Each player then earns <see cref="RewardPerFind"/>
    /// Jimmies per player they found, plus <see cref="WinnerBonus"/> for finding
    /// everyone; "results" is the leaderboard, best first.
    /// </summary>
    public partial class Match
    {
        public enum RoundPhase
        {
            Lobby,
            Setup,
            Hiding,
            Searching,
            Finished,
        }

        public static readonly TimeSpan HidingTime = TimeSpan.FromMinutes(1);
        public static readonly TimeSpan SearchingTime = TimeSpan.FromMinutes(1);

        /// <summary>Players needed to start a game.</summary>
        public const int MinPlayersToStart = 2;

        /// <summary>Jimmies (the in-game currency) earned for each player found.</summary>
        public const int RewardPerFind = 25;

        /// <summary>Extra Jimmies for the player who found everyone.</summary>
        public const int WinnerBonus = 50;

        private RoundPhase _roundPhase = RoundPhase.Lobby;

        /// <summary>Counts rounds in this match, so clients credit each reward once.</summary>
        private int _roundNumber;

        /// <summary>Players at the lobby screen (not in the AR screen).</summary>
        private readonly bool[] _atLobby = new bool[MaxPlayers];

        /// <summary>The last finished round's leaderboard, best first, until the next game starts.</summary>
        private RoundResult[] _results = [];

        private sealed record RoundResult(int Player, string Name, string Color, int Found, int Reward, bool Winner, bool Spectated);
        private DateTimeOffset _phaseEndsAt;
        private TimeSpan _phaseDuration;

        /// <summary>Bumped on every phase change so a stale phase timer does nothing.</summary>
        private int _phaseGeneration;

        /// <summary>Players whose device has resolved the current cloud anchor.</summary>
        private readonly bool[] _synced = new bool[MaxPlayers];

        /// <summary>Players who finished hiding this round.</summary>
        private readonly bool[] _doneHiding = new bool[MaxPlayers];

        /// <summary>[seeker, hider]: the seeker found the hider's object this round.</summary>
        private readonly bool[,] _found = new bool[MaxPlayers, MaxPlayers];

        /// <summary>Who found everyone this round; null until then (or if time ran out).</summary>
        private int? _winner;

        /// <summary>Why the round finished: "found", "time" or "notEnoughHiders"; null before then.</summary>
        private string? _endReason;

        /// <summary>Players needed in the searching phase: someone to search and someone to find.</summary>
        private const int MinHiders = 2;

        /// <summary>A player hides this round once they have a spot (locked in from searching on).</summary>
        private bool IsHiderLocked(int player) => _Players[player] is not null && _objects[player] is not null;

        private int HiderCountLocked() => Enumerable.Range(0, MaxPlayers).Count(IsHiderLocked);

        /// <summary>The anchor may only be replaced between rounds (it clears every object).</summary>
        private bool CanChangeAnchorLocked => _roundPhase == RoundPhase.Setup;

        private bool CanPlaceObjectLocked(int player) =>
            _roundPhase == RoundPhase.Hiding && !_doneHiding[player];

        /// <summary>During hiding a player may only see their own object.</summary>
        private bool HidesOthersObjectsLocked => _roundPhase is RoundPhase.Lobby or RoundPhase.Setup or RoundPhase.Hiding;

        private Task MarkSynced(ClientSession client, string? anchorId)
        {
            bool started;
            lock (this)
            {
                int index = Array.IndexOf(_Players, client);
                if (index < 0 || anchorId is null || anchorId != _cloudAnchorId) return Task.CompletedTask;
                if (_synced[index]) return Task.CompletedTask;
                _synced[index] = true;
                started = TryStartHidingLocked();
            }

            return started ? BroadcastRoundAndObjects() : BroadcastRound();
        }

        private Task MarkDoneHiding(ClientSession client)
        {
            bool searching = false;
            lock (this)
            {
                int index = Array.IndexOf(_Players, client);
                if (index < 0 || _roundPhase != RoundPhase.Hiding || _doneHiding[index]) return Task.CompletedTask;
                if (_objects[index] is null) return Task.CompletedTask; // hide something first
                _doneHiding[index] = true;
                if (AllPlayersLocked(_doneHiding))
                {
                    // Everyone is locked in: no need to wait out the clock.
                    EndHidingLocked();
                    searching = true;
                }
            }

            return searching ? BroadcastRoundAndObjects() : BroadcastRound();
        }

        /// <summary>Drops the sender's spot so they can pick another (only before locking in).</summary>
        private Task CancelSpot(ClientSession client)
        {
            int index;
            lock (this)
            {
                index = Array.IndexOf(_Players, client);
                if (index < 0 || _roundPhase != RoundPhase.Hiding || _doneHiding[index]) return Task.CompletedTask;
                if (_objects[index] is null) return Task.CompletedTask;
                _objects[index] = null;
            }

            // Only the sender ever saw it, so only the sender needs telling.
            return SendToPlayer(client, new { type = "objectRemoved", player = index });
        }

        /// <summary>
        /// Hiding is over: everyone with a spot is locked in and the rest spectate.
        /// Starts searching, or ends the round if there aren't two hiders.
        /// </summary>
        private void EndHidingLocked()
        {
            for (int i = 0; i < MaxPlayers; i++)
            {
                _doneHiding[i] = IsHiderLocked(i);
            }

            if (HiderCountLocked() < MinHiders)
            {
                FinishLocked(winner: null, reason: "notEnoughHiders");
            }
            else
            {
                StartPhaseLocked(RoundPhase.Searching, SearchingTime);
            }
        }

        private Task FindPlayer(ClientSession client, int target)
        {
            int seeker;
            lock (this)
            {
                seeker = Array.IndexOf(_Players, client);
                if (seeker < 0 || _roundPhase != RoundPhase.Searching) return Task.CompletedTask;
                if (!IsHiderLocked(seeker)) return Task.CompletedTask; // spectating this round
                if (target < 0 || target >= MaxPlayers || target == seeker) return Task.CompletedTask;
                if (_Players[target] is null || _objects[target] is null) return Task.CompletedTask;
                if (_found[seeker, target]) return Task.CompletedTask;

                _found[seeker, target] = true;
                if (HasFoundEveryoneLocked(seeker)) FinishLocked(seeker, "found"); // ends instantly
            }

            return BroadcastFound(seeker, target);
        }

        private async Task BroadcastFound(int seeker, int target)
        {
            await Broadcast(new { type = "playerFound", seeker, player = target });
            await BroadcastRound();
        }

        /// <summary>True when the seeker has found every other player who hid something.</summary>
        private bool HasFoundEveryoneLocked(int seeker)
        {
            bool anyTarget = false;
            for (int i = 0; i < MaxPlayers; i++)
            {
                if (i == seeker || _Players[i] is null || _objects[i] is null) continue;
                if (!_found[seeker, i]) return false;
                anyTarget = true;
            }
            return anyTarget;
        }

        /// <summary>Ends the round right away (a winner, or null when nobody won).</summary>
        private void FinishLocked(int? winner, string reason)
        {
            _phaseGeneration++; // stops the phase timer
            _roundPhase = RoundPhase.Finished;
            _winner = winner;
            _endReason = reason;
            State = MatchState.WaitingForPlayers;
            _results = BuildResultsLocked(winner);
            if (AllPlayersLocked(_atLobby)) ReturnToLobbyLocked(); // nobody is watching
        }

        /// <summary>Leaderboard for the round that just ended: most found first, winner on top.</summary>
        private RoundResult[] BuildResultsLocked(int? winner)
        {
            var results = new List<RoundResult>();
            for (int player = 0; player < MaxPlayers; player++)
            {
                if (_Players[player] is null) continue;
                bool spectated = _objects[player] is null;
                int found = Enumerable.Range(0, MaxPlayers).Count(i => _found[player, i]);
                bool won = winner == player;
                int reward = found * RewardPerFind + (won ? WinnerBonus : 0);
                results.Add(new RoundResult(player, _playerNames[player] ?? $"Player {player + 1}", NameColorLocked(player), found, reward, won, spectated));
            }
            return results
                .OrderByDescending(r => r.Winner)
                .ThenByDescending(r => r.Found)
                .ThenBy(r => r.Spectated)
                .ThenBy(r => r.Player)
                .ToArray();
        }

        /// <summary>From the lobby, when every player is at the lobby screen: starts a game.</summary>
        private async Task StartGame(ClientSession client)
        {
            int nextRound;
            lock (this)
            {
                if (Array.IndexOf(_Players, client) < 0 || _roundPhase != RoundPhase.Lobby) return;
                if (_Players.Count(p => p is not null) < MinPlayersToStart) return;
                if (!AllPlayersLocked(_atLobby)) return;

                _phaseGeneration++;
                ClearRoundLocked();
                Array.Clear(_synced); // everyone resolves the anchor again in the AR screen
                _roundPhase = RoundPhase.Setup;
                State = MatchState.RunningGame;
                nextRound = _roundNumber + 1;
            }

            await Broadcast(new { type = "gameStarted", roundNumber = nextRound });
            await BroadcastRoundAndObjects();
        }

        /// <summary>The AR screen opened ("game") or closed ("lobby").</summary>
        private Task SetScreen(ClientSession client, string? screen)
        {
            bool atLobby = screen == "lobby";
            if (!atLobby && screen != "game") return Task.CompletedTask;

            lock (this)
            {
                int index = Array.IndexOf(_Players, client);
                if (index < 0 || _atLobby[index] == atLobby) return Task.CompletedTask;
                _atLobby[index] = atLobby;

                // Back out before hiding starts: resolve the anchor again on return.
                if (atLobby && _roundPhase == RoundPhase.Setup) _synced[index] = false;

                if (_roundPhase == RoundPhase.Finished && AllPlayersLocked(_atLobby)) ReturnToLobbyLocked();
            }

            return BroadcastRound();
        }

        /// <summary>Called when a player takes a slot (they start at the lobby screen).</summary>
        private void OnPlayerJoinedLocked(int index)
        {
            _atLobby[index] = true;
            _synced[index] = false;
            _doneHiding[index] = false;
        }

        /// <summary>Called when the cloud anchor changes (only in Setup): nobody has the new one yet.</summary>
        private void OnAnchorChangedLocked()
        {
            Array.Clear(_synced);
            Array.Clear(_objects);
        }

        /// <summary>Called after a player slot was emptied.</summary>
        private Task OnPlayerLeft(int index)
        {
            bool phaseChanged = false;
            lock (this)
            {
                _synced[index] = false;
                _doneHiding[index] = false;
                _atLobby[index] = false;
                for (int i = 0; i < MaxPlayers; i++)
                {
                    _found[index, i] = false;
                    _found[i, index] = false;
                }

                if (_Players.All(p => p is null))
                {
                    ReturnToLobbyLocked();
                }
                else if (_roundPhase == RoundPhase.Setup)
                {
                    if (_Players.Count(p => p is not null) < MinPlayersToStart)
                    {
                        ReturnToLobbyLocked(); // can't play alone: the game is called off
                        phaseChanged = true;
                    }
                    else
                    {
                        phaseChanged = TryStartHidingLocked();
                    }
                }
                else if (_roundPhase == RoundPhase.Finished && AllPlayersLocked(_atLobby))
                {
                    ReturnToLobbyLocked();
                }
                else if (_roundPhase == RoundPhase.Hiding && AllPlayersLocked(_doneHiding))
                {
                    // The one still hiding left: everyone remaining is locked in.
                    EndHidingLocked();
                    phaseChanged = true;
                }
                else if (_roundPhase == RoundPhase.Searching)
                {
                    if (HiderCountLocked() < MinHiders)
                    {
                        // Nobody left to search for (or nobody left to search).
                        FinishLocked(winner: null, reason: "notEnoughHiders");
                        phaseChanged = true;
                    }
                    else
                    {
                        // The last player someone still had to find left.
                        for (int seeker = 0; seeker < MaxPlayers; seeker++)
                        {
                            if (IsHiderLocked(seeker) && HasFoundEveryoneLocked(seeker))
                            {
                                FinishLocked(seeker, "found");
                                phaseChanged = true;
                                break;
                            }
                        }
                    }
                }
            }

            return phaseChanged ? BroadcastRoundAndObjects() : BroadcastRound();
        }

        /// <summary>
        /// No game running; the next one starts with "startGame". The last
        /// results (and who won) stay until then, so the leaderboard and rewards
        /// still reach players who were already back at the lobby.
        /// </summary>
        private void ReturnToLobbyLocked()
        {
            _phaseGeneration++;
            _roundPhase = RoundPhase.Lobby;
            State = MatchState.WaitingForPlayers;
            Array.Clear(_doneHiding);
            Array.Clear(_objects);
            Array.Clear(_found);
            Array.Clear(_synced);
        }

        private void ClearRoundLocked()
        {
            Array.Clear(_doneHiding);
            Array.Clear(_objects);
            Array.Clear(_found);
            _winner = null;
            _endReason = null;
            _results = [];
        }

        private bool TryStartHidingLocked()
        {
            if (_roundPhase != RoundPhase.Setup) return false;
            if (_Players.Count(p => p is not null) < MinPlayersToStart) return false;
            if (!AllPlayersLocked(_synced)) return false;

            ClearRoundLocked();
            _roundNumber++;
            StartPhaseLocked(RoundPhase.Hiding, HidingTime);
            return true;
        }

        /// <summary>True when every occupied player slot has its flag set.</summary>
        private bool AllPlayersLocked(bool[] flags)
        {
            bool any = false;
            for (int i = 0; i < MaxPlayers; i++)
            {
                if (_Players[i] is null) continue;
                if (!flags[i]) return false;
                any = true;
            }
            return any;
        }

        private void StartPhaseLocked(RoundPhase phase, TimeSpan duration)
        {
            int generation = ++_phaseGeneration;
            _roundPhase = phase;
            _phaseDuration = duration;
            _phaseEndsAt = DateTimeOffset.UtcNow + duration;
            State = phase is RoundPhase.Hiding or RoundPhase.Searching
                ? MatchState.RunningGame
                : MatchState.WaitingForPlayers;

            CancellationToken token = cancellationSource.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(duration, token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                await OnPhaseTimeout(generation);
            });
        }

        private Task OnPhaseTimeout(int generation)
        {
            lock (this)
            {
                if (generation != _phaseGeneration) return Task.CompletedTask;
                switch (_roundPhase)
                {
                    case RoundPhase.Hiding:
                        EndHidingLocked(); // picked spots lock in; no spot means spectating
                        break;
                    case RoundPhase.Searching:
                        FinishLocked(winner: null, reason: "time");
                        break;
                    default:
                        return Task.CompletedTask;
                }
            }

            return BroadcastRoundAndObjects();
        }

        private object BuildRoundMessage()
        {
            lock (this)
            {
                bool timed = _roundPhase is RoundPhase.Hiding or RoundPhase.Searching;
                double remaining = timed ? Math.Max(0, (_phaseEndsAt - DateTimeOffset.UtcNow).TotalMilliseconds) : 0;
                return new
                {
                    type = "round",
                    phase = _roundPhase.ToString().ToLowerInvariant(),
                    roundNumber = _roundNumber,
                    remainingMs = (long)remaining,
                    durationMs = timed ? (long)_phaseDuration.TotalMilliseconds : 0,
                    synced = Enumerable.Range(0, MaxPlayers).Where(i => _Players[i] is not null && _synced[i]).ToArray(),
                    doneHiding = Enumerable.Range(0, MaxPlayers).Where(i => _Players[i] is not null && _doneHiding[i]).ToArray(),
                    // Once hiding is over, players without a spot sit the round out.
                    spectating = _roundPhase is RoundPhase.Searching or RoundPhase.Finished
                        ? Enumerable.Range(0, MaxPlayers).Where(i => _Players[i] is not null && _objects[i] is null).ToArray()
                        : [],
                    found = Enumerable.Range(0, MaxPlayers)
                        .Where(seeker => _Players[seeker] is not null)
                        .Select(seeker => new
                        {
                            seeker,
                            players = Enumerable.Range(0, MaxPlayers).Where(i => _found[seeker, i]).ToArray(),
                        })
                        .ToArray(),
                    atLobby = Enumerable.Range(0, MaxPlayers).Where(i => _Players[i] is not null && _atLobby[i]).ToArray(),
                    winner = _winner,
                    endReason = _endReason,
                    results = _results.Select(r => new
                    {
                        player = r.Player,
                        name = r.Name,
                        color = r.Color,
                        found = r.Found,
                        reward = r.Reward,
                        winner = r.Winner,
                        spectated = r.Spectated,
                    }).ToArray(),
                    minPlayers = MinPlayersToStart,
                };
            }
        }

        private Task BroadcastRound() => Broadcast(BuildRoundMessage());

        /// <summary>
        /// Sends the round state, then each client the objects it may see now
        /// (only its own while hiding; everyone's while searching).
        /// </summary>
        private async Task BroadcastRoundAndObjects()
        {
            await BroadcastRound();

            ClientSession[] recipients;
            lock (this)
            {
                recipients = _Players.Where(c => c is not null).Select(c => c!).Concat(_spectators).ToArray();
            }
            await Task.WhenAll(recipients.Select(c => SendToPlayer(c, BuildObjectsMessage(c))));
        }
    }
}
