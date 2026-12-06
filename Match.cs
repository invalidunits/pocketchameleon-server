using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WarButBetterBackend
{

    public partial class Match
    {
        public enum MatchState
        {
            WaitingForPlayers,
            Ready,
            RunningGame
        };

        /// <summary>Player slots per match. Keep in sync with Constants.maxPlayers in the Flutter app.</summary>
        public const int MaxPlayers = 4;

        /// <summary>Longest player name accepted. Keep in sync with Constants.maxPlayerNameLength.</summary>
        public const int MaxNameLength = 24;

        /// <summary>Longest match name accepted. Keep in sync with Constants.maxServerNameLength in the app.</summary>
        public const int MaxMatchNameLength = 24;

        /// <summary>Name colours a player may pick (bought in the app's shop). Keep in sync with NameColors in the app.</summary>
        public static readonly IReadOnlySet<string> AllowedNameColors =
            new HashSet<string>(StringComparer.Ordinal) { "Default", "Red", "Blue", "Yellow", "Orange", "Green", "Purple" };

        public volatile int Turn = 0;
        /// <summary>RunningGame while a round is hiding or searching (see Round.cs).</summary>
        public MatchState State { get; private set; }
        public Task? Game { get; private set; }
        public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
        /// <summary>The match's join code (see <see cref="MatchCode"/>).</summary>
        public string Id { get; private set; }

        /// <summary>Display name chosen by whoever created the match; "Match CODE" if none.</summary>
        public string Name { get; }

        /// <summary>When the match last had nobody connected (players or spectators). Null while occupied.</summary>
        public DateTimeOffset? EmptySince { get; private set; } = DateTimeOffset.UtcNow;

        public ClientSession?[] _Players = new ClientSession?[MaxPlayers];
        private readonly string?[] _playerNames = new string?[MaxPlayers];
        private readonly string?[] _nameColors = new string?[MaxPlayers];
        private readonly List<ClientSession> _spectators = [];

        /// <summary>
        /// One shared AR object per player slot, in the local frame of the match's
        /// ARCore cloud anchor: position in metres and orientation as a unit
        /// quaternion (qx, qy, qz, qw), both relative to the anchor.
        /// </summary>
        private readonly SharedObject?[] _objects = new SharedObject?[MaxPlayers];
        private sealed record SharedObject(double X, double Y, double Z, double Qx, double Qy, double Qz, double Qw);

        /// <summary>Largest distance (metres) from the shared origin an object may be placed.</summary>
        public const double MaxObjectDistance = 50;

        /// <summary>ARCore cloud anchor every player resolves; object positions are relative to it.</summary>
        private string? _cloudAnchorId;

        /// <summary>Longest cloud anchor id accepted (ARCore ids are well under this).</summary>
        public const int MaxCloudAnchorIdLength = 256;

        public int ConnectedPlayerCount
        {
            get
            {
                lock (this) return _Players.Count(x => x != null);
            }
        }

        public int SpectatorCount
        {
            get
            {
                lock (this) return _spectators.Count;
            }
        }

        public bool CanJoinAsPlayer
        {
            get
            {
                lock (this) return State == MatchState.WaitingForPlayers && _Players.Any(x => x is null);
            }
        }

        public Match(string Id, string? name = null)
        {
            this.Id = Id;
            Name = CleanMatchName(name) ?? $"Match {Id}";
            State = MatchState.WaitingForPlayers;
            cancellationSource = new CancellationTokenSource();
        }

        /// <summary>
        /// Adds a client as a player (returns its slot index) or as a spectator (returns null).
        /// Throws <see cref="InvalidOperationException"/> if a player slot was requested but none is free.
        /// </summary>
        public int? AddClient(ClientSession clientSession, bool asPlayer = true)
        {
            int? playerIndex = null;
            lock (this)
            {
                if (_Players.Contains(clientSession) || _spectators.Contains(clientSession))
                {
                    throw new InvalidOperationException("Client is already in this match.");
                }

                if (asPlayer)
                {
                    if (State != MatchState.WaitingForPlayers)
                    {
                        throw new InvalidOperationException("Match has already started.");
                    }

                    int index = Array.FindIndex(_Players, player => player is null);
                    if (index < 0)
                    {
                        throw new InvalidOperationException("Match is full.");
                    }

                    _Players[index] = clientSession;
                    _playerNames[index] = $"Player {index + 1}";
                    _nameColors[index] = "Default";
                    playerIndex = index;
                    OnPlayerJoinedLocked(index);
                }
                else
                {
                    _spectators.Add(clientSession);
                }

                EmptySince = null;
                clientSession.RecieveData += RecieveData;
                clientSession.Closed += RemoveClient;
            }

            return playerIndex;
        }

        public async Task RecieveData(ClientSession client, ReadOnlyMemory<byte> data, WebSocketReceiveResult result)
        {
            if (result.MessageType != WebSocketMessageType.Text || result.Count <= 0)
            {
                return;
            }

            JsonElement root;
            try
            {
                root = JsonSerializer.Deserialize<JsonElement>(data.Span[..result.Count]);
            }
            catch (JsonException)
            {
                return;
            }

            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out JsonElement typeElement)
                || typeElement.ValueKind != JsonValueKind.String)
            {
                return;
            }

            switch (typeElement.GetString())
            {
                case "setName":
                    if (root.TryGetProperty("name", out JsonElement nameElement) && nameElement.ValueKind == JsonValueKind.String)
                    {
                        await SetPlayerName(client, nameElement.GetString());
                    }
                    break;

                case "setNameColor":
                    if (root.TryGetProperty("color", out JsonElement colorElement) && colorElement.ValueKind == JsonValueKind.String)
                    {
                        await SetNameColor(client, colorElement.GetString());
                    }
                    break;

                case "getLobby":
                    await SendToPlayer(client, BuildLobbyMessage());
                    break;

                case "placeObject":
                    await PlaceObject(client, root);
                    break;

                case "setCloudAnchor":
                    if (root.TryGetProperty("id", out JsonElement idElement) && idElement.ValueKind == JsonValueKind.String)
                    {
                        await SetCloudAnchor(client, idElement.GetString());
                    }
                    break;

                case "getObjects":
                    await SendToPlayer(client, BuildObjectsMessage(client));
                    break;

                case "getRound":
                    await SendToPlayer(client, BuildRoundMessage());
                    break;

                case "synced":
                    await MarkSynced(client,
                        root.TryGetProperty("anchorId", out JsonElement syncedId) && syncedId.ValueKind == JsonValueKind.String
                            ? syncedId.GetString()
                            : null);
                    break;

                case "cancelSpot":
                    await CancelSpot(client);
                    break;

                case "doneHiding":
                    await MarkDoneHiding(client);
                    break;

                case "find":
                    if (root.TryGetProperty("player", out JsonElement targetElement)
                        && targetElement.ValueKind == JsonValueKind.Number
                        && targetElement.TryGetInt32(out int target))
                    {
                        await FindPlayer(client, target);
                    }
                    break;

                case "startGame":
                    await StartGame(client);
                    break;

                case "screen":
                    await SetScreen(client,
                        root.TryGetProperty("screen", out JsonElement screenElement) && screenElement.ValueKind == JsonValueKind.String
                            ? screenElement.GetString()
                            : null);
                    break;

                // TODO: game messages
            }
        }

        private Task SetPlayerName(ClientSession client, string? name)
        {
            name = name?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                return Task.CompletedTask;
            }

            if (name.Length > MaxNameLength)
            {
                name = name[..MaxNameLength];
            }

            lock (this)
            {
                int index = Array.IndexOf(_Players, client);
                if (index < 0) return Task.CompletedTask; // spectators don't have names
                _playerNames[index] = name;
            }

            return BroadcastLobby();
        }

        private Task SetNameColor(ClientSession client, string? color)
        {
            if (color is null || !AllowedNameColors.Contains(color))
            {
                return Task.CompletedTask;
            }

            lock (this)
            {
                int index = Array.IndexOf(_Players, client);
                if (index < 0 || _nameColors[index] == color) return Task.CompletedTask;
                _nameColors[index] = color;
            }

            return BroadcastLobby();
        }

        /// <summary>Trims a requested match name; null if it's empty.</summary>
        public static string? CleanMatchName(string? name)
        {
            name = name?.Trim();
            if (string.IsNullOrEmpty(name)) return null;
            name = new string(name.Where(c => !char.IsControl(c)).ToArray());
            if (name.Length > MaxMatchNameLength) name = name[..MaxMatchNameLength].TrimEnd();
            return name.Length == 0 ? null : name;
        }

        /// <summary>Colour of a player's name, "Default" if unset. Call under the lock.</summary>
        private string NameColorLocked(int index) => _nameColors[index] ?? "Default";

        private static bool TryGetFinite(JsonElement root, string name, out double value)
        {
            value = 0;
            return root.TryGetProperty(name, out JsonElement element)
                   && element.ValueKind == JsonValueKind.Number
                   && element.TryGetDouble(out value)
                   && double.IsFinite(value);
        }

        /// <summary>
        /// Stores the sender's object position. Objects can only be placed while
        /// hiding, so it is echoed to the sender alone; everyone sees it once
        /// searching starts.
        /// </summary>
        private Task PlaceObject(ClientSession client, JsonElement root)
        {
            if (!TryGetFinite(root, "x", out double x)
                || !TryGetFinite(root, "y", out double y)
                || !TryGetFinite(root, "z", out double z))
            {
                return Task.CompletedTask;
            }

            // Orientation; missing or degenerate means no rotation.
            TryGetFinite(root, "qx", out double qx);
            TryGetFinite(root, "qy", out double qy);
            TryGetFinite(root, "qz", out double qz);
            if (!TryGetFinite(root, "qw", out double qw)) qw = 1;
            double qLength = Math.Sqrt(qx * qx + qy * qy + qz * qz + qw * qw);
            if (qLength < 1e-6)
            {
                (qx, qy, qz, qw) = (0, 0, 0, 1);
            }
            else
            {
                (qx, qy, qz, qw) = (qx / qLength, qy / qLength, qz / qLength, qw / qLength);
            }

            if (Math.Abs(x) > MaxObjectDistance || Math.Abs(y) > MaxObjectDistance || Math.Abs(z) > MaxObjectDistance)
            {
                return Task.CompletedTask;
            }

            int index;
            lock (this)
            {
                index = Array.IndexOf(_Players, client);
                if (index < 0) return Task.CompletedTask; // spectators can't place objects
                if (_cloudAnchorId is null) return Task.CompletedTask; // nothing to be relative to yet
                if (!CanPlaceObjectLocked(index)) return Task.CompletedTask;
                _objects[index] = new SharedObject(x, y, z, qx, qy, qz, qw);
            }

            return SendToPlayer(client, new { type = "objectPlaced", player = index, x, y, z, qx, qy, qz, qw });
        }

        /// <summary>
        /// Replaces the match's cloud anchor. Objects were relative to the old anchor,
        /// so they are cleared; everyone resolves the new one.
        /// </summary>
        private async Task SetCloudAnchor(ClientSession client, string? id)
        {
            id = id?.Trim();
            if (string.IsNullOrEmpty(id) || id.Length > MaxCloudAnchorIdLength)
            {
                return;
            }

            lock (this)
            {
                if (Array.IndexOf(_Players, client) < 0) return; // spectators can't host
                if (!CanChangeAnchorLocked) return; // not mid-round
                _cloudAnchorId = id;
                OnAnchorChangedLocked(); // clears objects; everyone must sync again
            }

            await Broadcast(new { type = "cloudAnchor", id });
            await BroadcastRound();
        }

        /// <summary>The objects <paramref name="viewer"/> may see right now.</summary>
        private object BuildObjectsMessage(ClientSession viewer)
        {
            lock (this)
            {
                int viewerIndex = Array.IndexOf(_Players, viewer);
                bool onlyOwn = HidesOthersObjectsLocked;
                return new
                {
                    type = "objects",
                    cloudAnchorId = _cloudAnchorId,
                    objects = _objects
                        .Select((o, index) => (o, index))
                        .Where(e => e.o is not null && (!onlyOwn || e.index == viewerIndex))
                        .Select(e => new { player = e.index, x = e.o!.X, y = e.o.Y, z = e.o.Z, qx = e.o.Qx, qy = e.o.Qy, qz = e.o.Qz, qw = e.o.Qw })
                        .ToArray(),
                };
            }
        }

        public void RemoveClient(ClientSession clientSession)
        {
            int removedObjectPlayer = -1;
            int removedPlayer = -1;
            lock (this)
            {
                int playerIndex = Array.IndexOf(_Players, clientSession);
                if (playerIndex >= 0)
                {
                    _Players[playerIndex] = null;
                    _playerNames[playerIndex] = null;
                    _nameColors[playerIndex] = null;
                    removedPlayer = playerIndex;
                    if (_objects[playerIndex] is not null)
                    {
                        _objects[playerIndex] = null;
                        removedObjectPlayer = playerIndex;
                    }
                }
                else if (!_spectators.Remove(clientSession))
                {
                    return;
                }

                clientSession.RecieveData -= RecieveData;
                clientSession.Closed -= RemoveClient;

                if (_Players.All(p => p is null) && _spectators.Count == 0)
                {
                    EmptySince = DateTimeOffset.UtcNow;
                }
            }

            if (removedObjectPlayer >= 0)
            {
                _ = Broadcast(new { type = "objectRemoved", player = removedObjectPlayer });
            }
            if (removedPlayer >= 0)
            {
                _ = OnPlayerLeft(removedPlayer);
            }
            _ = BroadcastLobby();
        }

        /// <summary>Snapshot of the players in each occupied slot.</summary>
        public object[] GetPlayers()
        {
            lock (this)
            {
                return _Players
                    .Select((player, index) => (player, index))
                    .Where(x => x.player is not null)
                    .Select(x => (object)new { index = x.index, name = _playerNames[x.index], color = NameColorLocked(x.index) })
                    .ToArray();
            }
        }

        private object BuildLobbyMessage()
        {
            lock (this)
            {
                return new
                {
                    type = "lobby",
                    matchId = Id,
                    name = Name,
                    state = State.ToString(),
                    connectedPlayers = _Players.Count(p => p is not null),
                    spectators = _spectators.Count,
                    maxPlayers = MaxPlayers,
                    players = GetPlayers(),
                };
            }
        }

        /// <summary>Sends the current lobby (player list, state) to everyone in the match.</summary>
        public Task BroadcastLobby() => Task.WhenAll(Broadcast(BuildLobbyMessage()), BroadcastRound());

        private Task Broadcast(object payload)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
            ClientSession[] recipients;
            lock (this)
            {
                recipients = _Players
                    .Where(c => c is not null)
                    .Select(c => c!)
                    .Concat(_spectators)
                    .ToArray();
            }

            return Task.WhenAll(recipients.Select(c => c.SendAsync(bytes, cancellationSource.Token)));
        }

        private Task SendToPlayer(ClientSession? player, object payload)
        {
            if (player is null)
            {
                return Task.CompletedTask;
            }

            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
            return player.SendAsync(bytes, cancellationSource.Token);
        }

        private readonly CancellationTokenSource cancellationSource;
    }
}
