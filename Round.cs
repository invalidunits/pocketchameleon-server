using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace WarButBetterBackend
{
    /// <summary>
    /// Hide-and-seek round on top of the shared AR scene:
    /// Setup (players resolve the shared anchor) → Hiding → Searching → Finished.
    ///
    /// Messages (client → server):
    ///   {"type":"synced","anchorId"}  this device has the match's current cloud anchor
    ///   {"type":"doneHiding"}         lock my object; needs one placed during hiding
    ///   {"type":"find","player"}      while searching: I found this player's object
    ///   {"type":"newRound"}           after Finished: clear objects and hide again
    ///   {"type":"getRound"}
    /// Server → client:
    ///   {"type":"round","phase","remainingMs","durationMs","synced":[...],"doneHiding":[...],
    ///    "found":[{"seeker","players":[...]}],"winner","minPlayers"}
    ///   {"type":"playerFound","seeker","player"}
    ///
    /// The round ends as soon as one player has found every other player who hid
    /// (that player is the winner), or when searching time runs out (no winner).
    /// </summary>
    public partial class Match
    {
        public enum RoundPhase
        {
            Setup,
            Hiding,
            Searching,
            Finished,
        }

        public static readonly TimeSpan HidingTime = TimeSpan.FromMinutes(1);
        public static readonly TimeSpan SearchingTime = TimeSpan.FromMinutes(1);

        /// <summary>Players needed before hiding starts automatically.</summary>
        public const int MinPlayersToStart = 2;

        private RoundPhase _roundPhase = RoundPhase.Setup;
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

        /// <summary>The anchor may only be replaced between rounds (it clears every object).</summary>
        private bool CanChangeAnchorLocked => _roundPhase is RoundPhase.Setup or RoundPhase.Finished;

        private bool CanPlaceObjectLocked(int player) =>
            _roundPhase == RoundPhase.Hiding && !_doneHiding[player];

        /// <summary>During hiding a player may only see their own object.</summary>
        private bool HidesOthersObjectsLocked => _roundPhase is RoundPhase.Setup or RoundPhase.Hiding;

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
                    // Everyone is hidden: no need to wait out the clock.
                    StartPhaseLocked(RoundPhase.Searching, SearchingTime);
                    searching = true;
                }
            }

            return searching ? BroadcastRoundAndObjects() : BroadcastRound();
        }

        private Task FindPlayer(ClientSession client, int target)
        {
            int seeker;
            lock (this)
            {
                seeker = Array.IndexOf(_Players, client);
                if (seeker < 0 || _roundPhase != RoundPhase.Searching) return Task.CompletedTask;
                if (target < 0 || target >= MaxPlayers || target == seeker) return Task.CompletedTask;
                if (_Players[target] is null || _objects[target] is null) return Task.CompletedTask;
                if (_found[seeker, target]) return Task.CompletedTask;

                _found[seeker, target] = true;
                if (HasFoundEveryoneLocked(seeker)) FinishLocked(seeker); // ends instantly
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

        /// <summary>Ends the round right away (a winner, or null when time ran out).</summary>
        private void FinishLocked(int? winner)
        {
            _phaseGeneration++; // stops the searching timer
            _roundPhase = RoundPhase.Finished;
            _winner = winner;
            State = MatchState.WaitingForPlayers;
        }

        private Task NewRound(ClientSession client)
        {
            lock (this)
            {
                if (Array.IndexOf(_Players, client) < 0 || _roundPhase != RoundPhase.Finished) return Task.CompletedTask;
                ResetRoundLocked(keepSynced: true);
                TryStartHidingLocked();
            }

            return BroadcastRoundAndObjects();
        }

        /// <summary>Called when the cloud anchor changes: nobody has the new one yet.</summary>
        private void OnAnchorChangedLocked()
        {
            ResetRoundLocked(keepSynced: false);
        }

        /// <summary>Called after a player slot was emptied.</summary>
        private Task OnPlayerLeft(int index)
        {
            bool phaseChanged = false;
            lock (this)
            {
                _synced[index] = false;
                _doneHiding[index] = false;
                for (int i = 0; i < MaxPlayers; i++)
                {
                    _found[index, i] = false;
                    _found[i, index] = false;
                }

                if (_Players.All(p => p is null))
                {
                    ResetRoundLocked(keepSynced: false);
                }
                else if (_roundPhase == RoundPhase.Setup)
                {
                    phaseChanged = TryStartHidingLocked();
                }
                else if (_roundPhase == RoundPhase.Hiding && AllPlayersLocked(_doneHiding))
                {
                    // The one still hiding left: everyone remaining is done.
                    StartPhaseLocked(RoundPhase.Searching, SearchingTime);
                    phaseChanged = true;
                }
                else if (_roundPhase == RoundPhase.Searching)
                {
                    // The last player someone still had to find left.
                    for (int seeker = 0; seeker < MaxPlayers; seeker++)
                    {
                        if (_Players[seeker] is not null && HasFoundEveryoneLocked(seeker))
                        {
                            FinishLocked(seeker);
                            phaseChanged = true;
                            break;
                        }
                    }
                }
            }

            return phaseChanged ? BroadcastRoundAndObjects() : BroadcastRound();
        }

        private void ResetRoundLocked(bool keepSynced)
        {
            _phaseGeneration++;
            _roundPhase = RoundPhase.Setup;
            State = MatchState.WaitingForPlayers;
            Array.Clear(_doneHiding);
            Array.Clear(_objects);
            Array.Clear(_found);
            _winner = null;
            if (!keepSynced) Array.Clear(_synced);
        }

        private bool TryStartHidingLocked()
        {
            if (_roundPhase != RoundPhase.Setup) return false;
            if (_Players.Count(p => p is not null) < MinPlayersToStart) return false;
            if (!AllPlayersLocked(_synced)) return false;

            Array.Clear(_doneHiding);
            Array.Clear(_objects);
            Array.Clear(_found);
            _winner = null;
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
                        StartPhaseLocked(RoundPhase.Searching, SearchingTime);
                        break;
                    case RoundPhase.Searching:
                        FinishLocked(winner: null); // time's up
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
                    remainingMs = (long)remaining,
                    durationMs = timed ? (long)_phaseDuration.TotalMilliseconds : 0,
                    synced = Enumerable.Range(0, MaxPlayers).Where(i => _Players[i] is not null && _synced[i]).ToArray(),
                    doneHiding = Enumerable.Range(0, MaxPlayers).Where(i => _Players[i] is not null && _doneHiding[i]).ToArray(),
                    found = Enumerable.Range(0, MaxPlayers)
                        .Where(seeker => _Players[seeker] is not null)
                        .Select(seeker => new
                        {
                            seeker,
                            players = Enumerable.Range(0, MaxPlayers).Where(i => _found[seeker, i]).ToArray(),
                        })
                        .ToArray(),
                    winner = _winner,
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
