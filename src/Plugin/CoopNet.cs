using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Configuration;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using RebirthApiClient.Core;
using RebirthApiClient.Core.Room;
using RebirthApiClient.Unity.Room;
using UnityEngine;

namespace StageTourEnhanced
{
    internal static class CoopNet
    {
        public const string Tag = "ste";
        public const int Protocol = SongLibrarySnapshot.Protocol;

        public static RoomHandle Room;
        public static readonly Dictionary<string, string> Peers = new();
        public static event Action<string, JsonObject> Received;

        private static string _log;
        private static string _lastState;
        private static string _helloRoom;
        private static float _nextPoll;
        internal static ConfigEntry<bool> DebugNoHelloSongs;
        internal static ConfigEntry<int> DebugHelloDummyBytes;
        internal static ConfigEntry<int> DebugChunkBurstCount;
        private static long _lastHelloTimestamp;
        private static int _lastHelloSongCount;
        private static int _lastHelloBytes;
        private static readonly SongLibrarySnapshot EmptyLibrary = new(Array.Empty<string>());
        private static SongLibrarySnapshot _library;
        private static bool _lastDebugNoSongs;
        private static int _lastDummyBytes;
        private static bool _helloReplyPending;
        private static bool _helloAnnouncementPending;
        private static bool _soloLogged;
        private static float _nextChunkAt;
        private static readonly HashSet<string> _activePeers = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, (string Hash, int Count)> _advertisements = new();
        private static readonly Dictionary<string, IncomingSongLibrary> _incomingLibraries = new();
        private static readonly Dictionary<string, OutgoingLibrary> _outgoingLibraries = new();
        private static readonly Dictionary<string, string> _sentLibraries = new();
        private static readonly Queue<string> _chunkQueue = new();
        private static readonly ConcurrentQueue<LibraryMessage> _libraryMessages = new();
        private static readonly object _diagnosticLock = new();
        private static readonly Dictionary<(IntPtr Pointer, string Id), RoomDiagnostics> _roomDiagnosticsByRoom = new();
        private static RoomDiagnostics _roomDiagnostics;
        private static DebugChunkBurst _debugChunkBurst;

        private sealed class RoomDiagnostics
        {
            public IntPtr Pointer;
            public string Id;
            public long MessagesSent;
            public int DisconnectLogged;
        }

        private sealed class DebugChunkBurst
        {
            public IntPtr Room;
            public string Account;
            public int Count;
            public int Sent;
            public long Bytes;
            public bool Waiting;
            public UniTask<Result> Pending;
        }

        private sealed class LibraryMessage
        {
            public IntPtr Room;
            public string From;
            public string Kind;
            public JsonObject Payload;
            public long ReceivedAt;
        }

        private sealed class OutgoingLibrary
        {
            public string Hash;
            public Task<string[]> Preparation;
            public string[] Chunks;
            public int Next;
        }

        public static void Init(Harmony harmony)
        {
            DebugNoHelloSongs = Plugin.Cfg.Bind("Debug", "DebugNoHelloSongs", false,
                "Debug only: advertise an empty library and never send real song IDs. Songs remain loaded locally; shared-library Tour filtering will not work while enabled.");
            DebugHelloDummyBytes = Plugin.Cfg.Bind("Debug", "DebugHelloDummyBytes", 0,
                "Debug only: a positive value sends one dummy-filled hello immediately after each room join, even when alone, to approximately this many serialized UTF-8 bytes including mod metadata (not the game's room envelope). This probe never includes real song IDs. Zero disables the join probe.");
            DebugChunkBurstCount = Plugin.Cfg.Bind("Debug", "DebugChunkBurstCount", 0,
                "Debug only. Sends N dummy chunk messages in a row after joining a room, even when solo.");
            _log = Path.Combine(Plugin.DataDir, "coop-log.txt");
            try { File.WriteAllText(_log, $"Stage Tour Enhanced {Plugin.VERSION} co-op log {DateTime.Now}\n"); } catch { }
            RefreshLibrary();
            PatchDisconnectDiagnostic(harmony);
            var onMsg = AccessTools.Method(typeof(RoomHandle), "_OnRoomMessage");
            if (onMsg == null) { Plugin.L.LogWarning("CoopNet: _OnRoomMessage not found"); return; }
            harmony.Patch(onMsg, prefix: new HarmonyMethod(typeof(CoopNet), nameof(OnRoomMessagePrefix)));
            // _OnRoomMessage can be inlined into the message loop, so also listen where player messages are handled.
            var onPlayer = AccessTools.Method(typeof(RoomHandle), "_HandlePlayerMessage");
            if (onPlayer != null) harmony.Patch(onPlayer, prefix: new HarmonyMethod(typeof(CoopNet), nameof(OnRoomMessagePrefix)));
            else Plugin.L.LogWarning("CoopNet: _HandlePlayerMessage not found");
        }

        public static readonly Dictionary<string, HashSet<string>> PeerSongs = new();
        private static IntPtr _lastMessage;
        private static string _lastMessageJson;
        private static readonly HashSet<string> _chatter = new();
        public static void ResetChatterLog() => _chatter.Clear();

        public static string MyAccount()
        {
            try { return Room?.OwnedAccountId.ToString() ?? ""; } catch { return ""; }
        }

        public static void Log(string s)
        {
            try { File.AppendAllText(_log, $"{DateTime.Now:HH:mm:ss.fff} {s}\n"); } catch { }
        }

        private static void PatchDisconnectDiagnostic(Harmony harmony)
        {
            // Native room events enter through this virtual interface implementation. The non-virtual
            // async helper can be inlined/bypassed by IL2CPP, so hooking that helper alone is insufficient.
            var socialEvent = AccessTools.Method(typeof(RebirthClient.Common.Players.Network.SocialManager),
                "RebirthApiClient_Unity_Room_IOnRoomDisconnectedRoomEventHandler_OnRoomDisconnected", new[] { typeof(RoomHandle) });
            var roomEvent = AccessTools.Method(typeof(RoomHandle), "_OnRoomDisconnected");
            foreach (var hook in new[]
            {
                (Target: socialEvent, Prefix: nameof(RoomDisconnectedDiagnostic), Label: "SocialManager.OnRoomDisconnected"),
                (Target: roomEvent, Prefix: nameof(RoomHandleDisconnectedDiagnostic), Label: "RoomHandle._OnRoomDisconnected"),
            })
            {
                if (hook.Target == null) { Plugin.L.LogWarning("Co-op diagnostic: " + hook.Label + " not found"); continue; }
                try
                {
                    harmony.Patch(hook.Target, prefix: new HarmonyMethod(typeof(CoopNet), hook.Prefix));
                    Plugin.L.LogInfo("Co-op diagnostic: hooked " + hook.Label + " (prefix)");
                }
                catch (Exception e) { Plugin.L.LogWarning("Co-op diagnostic: could not hook " + hook.Label + ": " + e.Message); }
            }
        }

        private static RoomDiagnostics GetRoomDiagnostics(RoomHandle room, bool joining = false, bool makeCurrent = true)
        {
            if (room == null) return Volatile.Read(ref _roomDiagnostics);
            string id = room.RoomId.ToString();
            lock (_diagnosticLock)
            {
                var key = (room.Pointer, id);
                if (!_roomDiagnosticsByRoom.TryGetValue(key, out var state) ||
                    (joining && Volatile.Read(ref state.DisconnectLogged) != 0))
                    _roomDiagnosticsByRoom[key] = state = new RoomDiagnostics { Pointer = room.Pointer, Id = id };
                if (makeCurrent) Volatile.Write(ref _roomDiagnostics, state);
                return state;
            }
        }

        private static void RoomDisconnectedDiagnostic(RoomHandle __0) => LogRoomDisconnected(__0, "social-room-event");

        private static void RoomHandleDisconnectedDiagnostic(RoomHandle __instance) => LogRoomDisconnected(__instance, "room-handle-event");

        private static void LogRoomDisconnected(RoomHandle room, string source)
        {
            try
            {
                var state = GetRoomDiagnostics(room, makeCurrent: false);
                if (state == null || Interlocked.CompareExchange(ref state.DisconnectLogged, 1, 0) != 0) return;
                long last = Interlocked.Read(ref _lastHelloTimestamp);
                string elapsed = last == 0 ? "never" :
                    ((Stopwatch.GetTimestamp() - last) / (double)Stopwatch.Frequency).ToString("0.000") + "s";
                Plugin.L.LogInfo($"Co-op disconnect: room={state.Id} messagesSent={Interlocked.Read(ref state.MessagesSent)} source={source} sinceLastSendHello={elapsed} songs={Volatile.Read(ref _lastHelloSongCount)} bytes={Volatile.Read(ref _lastHelloBytes)}");
            }
            catch (Exception e) { Plugin.L.LogWarning("Co-op disconnect diagnostic failed: " + e.Message); }
        }

        private static bool OnRoomMessagePrefix(RoomHandle __instance, RoomMessageWrap message)
        {
            try
            {
                Room = __instance;
                if (message == null) return true;
                var data = message.Data;
                string json = data == null ? "" : data.ToJsonString(null);
                if (message.Pointer == _lastMessage && json == _lastMessageJson) return true; // already seen by the other hook
                _lastMessage = message.Pointer;
                _lastMessageJson = json;
                bool ours = message.Type == RoomMessageType.Player && json.Contains("\"" + Tag + "\"");
                if (!ours)
                {
                    // The game's own keep-alive/sync chatter arrives every couple of seconds; log each kind once per song.
                    var key = json.Contains("HostAlive") ? "HostAlive" : json.Contains("SyncResponse") ? "SyncResponse" : json.Contains("SyncStart") ? "SyncStart" : json.Contains("LoadComplete") ? "LoadComplete" : null;
                    if (key == null || _chatter.Add(key)) Log($"room {message.Type}: {Trim(json, 600)}");
                    return true;
                }
                var node = JsonNode.Parse(json) as JsonObject;
                var payload = FindPayload(node);
                if (payload == null) { Log("ste message without payload: " + Trim(json, 300)); return false; }
                string from = node?["Player"]?.ToString() ?? node?["player"]?.ToString() ?? "?";
                string kind = payload[Tag]?.ToString() ?? "";
                Log($"<- {kind} from {from}");
                var acct = payload["acct"]?.ToString();
                if (!string.IsNullOrEmpty(acct) && acct == MyAccount()) return false; // our own message echoed back
                if (!string.IsNullOrEmpty(acct)) from = acct;
                if (kind == "hello" || kind == "songs.chunk")
                {
                    // Room callbacks can run off the Unity thread. Handshakes and sends run in Tick only.
                    _libraryMessages.Enqueue(new LibraryMessage
                    {
                        Room = __instance.Pointer, From = from, Kind = kind, Payload = payload,
                        ReceivedAt = Stopwatch.GetTimestamp(),
                    });
                    return false;
                }
                Received?.Invoke(kind, payload);
                return false;
            }
            catch (Exception e)
            {
                Log("message hook failed: " + e.Message);
                return true;
            }
        }

        private static JsonObject FindPayload(JsonObject node)
        {
            if (node == null) return null;
            if (node.ContainsKey(Tag)) return node;
            foreach (var kv in node)
                if (kv.Value is JsonObject child && FindPayload(child) is JsonObject found) return found;
            return null;
        }

        public static bool Send(string kind, JsonObject payload = null)
        {
            if (Room == null) return false;
            try
            {
                payload ??= new JsonObject();
                AddMetadata(kind, payload);
                return SendSerialized(kind, payload.ToJsonString());
            }
            catch (Exception e)
            {
                Log($"send {kind} failed: {e.Message}");
                return false;
            }
        }

        private static void AddMetadata(string kind, JsonObject payload)
        {
            payload[Tag] = kind;
            payload["p"] = Protocol;
            payload["acct"] = MyAccount();
        }

        private static bool SendSerialized(string kind, string text) => SendSerialized(kind, text, out _, out _);

        private static bool SendSerialized(string kind, string text, out UniTask<Result> completion, out string error)
        {
            completion = default;
            error = null;
            var room = Room;
            if (room == null) { error = "No room is available"; return false; }
            try
            {
                var il = Il2CppSystem.Text.Json.Nodes.JsonNode.Parse(text, new Il2CppSystem.Nullable<Il2CppSystem.Text.Json.Nodes.JsonNodeOptions>(), new Il2CppSystem.Text.Json.JsonDocumentOptions())
                    .Cast<Il2CppSystem.Text.Json.Nodes.JsonObject>();
                completion = room.PublishRoomMessage(il, new Il2CppSystem.Threading.CancellationToken());
                Interlocked.Increment(ref GetRoomDiagnostics(room).MessagesSent);
                Log($"-> {kind}: {Trim(text, 400)}");
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                Log($"send {kind} failed: {e.Message}");
                return false;
            }
        }

        private static void SendHello(bool reply, bool debugJoinProbe = false)
        {
            bool dummyProbe = debugJoinProbe && DebugHelloDummyBytes.Value > 0 && Room?.JoinStatus == RoomHandle.EJoinStatus.Joined;
            if (!HasOtherPlayers() && !dummyProbe) return;
            bool suppressSongs = DebugNoHelloSongs.Value || dummyProbe;
            var library = suppressSongs ? EmptyLibrary : _library;
            var p = library.CreateHello(Plugin.VERSION, reply);
            JsonArray songs = null;
            if (suppressSongs) p["songs"] = songs = new JsonArray();
            AddMetadata("hello", p);
            if (dummyProbe)
                FillDummySongs(p, songs, DebugHelloDummyBytes.Value);
            // Reuse this exact serialization for publishing so measurement adds no second full serialization.
            string text = p.ToJsonString();
            Interlocked.Exchange(ref _lastHelloTimestamp, Stopwatch.GetTimestamp());
            Volatile.Write(ref _lastHelloSongCount, songs?.Count ?? library.Count);
            Volatile.Write(ref _lastHelloBytes, Encoding.UTF8.GetByteCount(text));
            Plugin.L.LogInfo($"Co-op hello: reply={reply} songs={_lastHelloSongCount} bytes={_lastHelloBytes} protocol={Protocol} debug={suppressSongs}");
            SendSerialized("hello", text);
        }

        private static void FillDummySongs(JsonObject payload, JsonArray songs, int targetBytes)
        {
            long bytes = Encoding.UTF8.GetByteCount(payload.ToJsonString());
            while (bytes < targetBytes)
            {
                // ASCII IDs have the same length as real IDs, but cannot match a real chart hash.
                string id = "custom_dummy_" + songs.Count.ToString("x10");
                bytes += id.Length + 2 + (songs.Count == 0 ? 0 : 1); // quotes and comma
                songs.Add(id);
            }
        }

        private static float _nextHello;

        private static void RefreshLibrary()
        {
            bool changed = _library == null || _library.Count != CustomSongs.ById.Count;
            bool debugChanged = _lastDebugNoSongs != DebugNoHelloSongs.Value || _lastDummyBytes != DebugHelloDummyBytes.Value;
            if (!changed && !debugChanged) return;
            if (changed)
            {
                _library = new SongLibrarySnapshot(CustomSongs.ById.Keys);
                Plugin.L.LogInfo($"Co-op library cache: songs={_library.Count} hash={_library.Hash} protocol={Protocol}");
            }
            _lastDebugNoSongs = DebugNoHelloSongs.Value;
            _lastDummyBytes = DebugHelloDummyBytes.Value;
            PeerSongs.Clear();
            _advertisements.Clear();
            _incomingLibraries.Clear();
            _outgoingLibraries.Clear();
            _sentLibraries.Clear();
            _chunkQueue.Clear();
            _helloAnnouncementPending = true;
            _nextHello = 0;
        }

        private static void HandleHello(string from, JsonObject payload)
        {
            bool isNew = !Peers.ContainsKey(from);
            Peers[from] = payload["v"]?.ToString() ?? "?";
            _nextHello = 0;
            if (isNew) Plugin.L.LogInfo($"Co-op: Stage Tour Enhanced {Peers[from]} found on a player in this room.");
            if (payload["reply"]?.GetValue<bool>() != true) _helloReplyPending = true;

            // Protocol 1 sent a complete inline list. Debug payloads deliberately use the same path.
            if (payload["songs"] is JsonArray songs)
            {
                var set = new HashSet<string>(StringComparer.Ordinal);
                foreach (var node in songs)
                {
                    string id = node?.GetValue<string>();
                    if (!string.IsNullOrEmpty(id)) set.Add(id);
                }
                PeerSongs[from] = set;
                _incomingLibraries.Remove(from);
                _outgoingLibraries.Remove(from);
                _advertisements.Remove(from);
                Plugin.L.LogInfo($"Co-op library: peer={from} inline list cached songs={set.Count}");
            }
            else if ((payload["p"]?.GetValue<int>() ?? 1) >= Protocol)
            {
                string hash = payload["hash"]?.GetValue<string>();
                int count = payload["count"]?.GetValue<int>() ?? -1;
                if (count < 0 || hash == null || hash.Length != 64 || hash.Any(c => !Uri.IsHexDigit(c)))
                    throw new InvalidDataException("Invalid song library advertisement");
                var local = DebugNoHelloSongs.Value ? EmptyLibrary : _library;
                bool changed = !_advertisements.TryGetValue(from, out var previous) || previous.Hash != hash || previous.Count != count;
                _advertisements[from] = (hash, count);
                if (changed)
                {
                    PeerSongs.Remove(from);
                    _incomingLibraries.Remove(from);
                    _outgoingLibraries.Remove(from);
                    _sentLibraries.Remove(from);
                }
                if (hash == local.Hash && count == local.Count)
                {
                    if (changed || !PeerSongs.ContainsKey(from)) PeerSongs[from] = local.CopyIds();
                    _incomingLibraries.Remove(from);
                    _outgoingLibraries.Remove(from);
                    if (changed) Plugin.L.LogInfo($"Co-op library: peer={from} hash match songs={count}; no chunks needed");
                }
                else
                {
                    if (!PeerSongs.ContainsKey(from) && !_incomingLibraries.ContainsKey(from))
                        _incomingLibraries[from] = new IncomingSongLibrary(hash, count);
                    if (changed) Plugin.L.LogInfo($"Co-op library: peer={from} hash mismatch local={local.Count} remote={count}; exchanging chunks");
                    QueueLibrary(from, local);
                }
            }
            Received?.Invoke("hello", payload);
        }

        private static void QueueLibrary(string peer, SongLibrarySnapshot library)
        {
            if (_outgoingLibraries.ContainsKey(peer) || (_sentLibraries.TryGetValue(peer, out var sent) && sent == library.Hash)) return;
            string account = MyAccount(); // Read IL2CPP state on the update thread, before starting managed-only work.
            _outgoingLibraries[peer] = new OutgoingLibrary
            {
                Hash = library.Hash,
                Preparation = Task.Run(() => library.BuildChunks(account, peer)),
            };
            _chunkQueue.Enqueue(peer);
        }

        private static void HandleChunk(string from, JsonObject payload)
        {
            if (payload["to"]?.GetValue<string>() != MyAccount() || !_incomingLibraries.TryGetValue(from, out var incoming)) return;
            var result = incoming.Add(payload, out var completed);
            if (result == SongChunkResult.Complete)
            {
                PeerSongs[from] = completed;
                _incomingLibraries.Remove(from);
                Plugin.L.LogInfo($"Co-op library: peer={from} complete songs={completed.Count} hash={incoming.Hash}");
            }
            else if (result == SongChunkResult.Invalid)
            {
                _incomingLibraries.Remove(from);
                Plugin.L.LogWarning($"Co-op library: peer={from} invalid chunk; partial list discarded");
            }
        }

        private static void DrainLibraryMessages()
        {
            for (int i = 0; i < 8 && _libraryMessages.TryDequeue(out var message); i++)
            {
                if (message.Room != Room.Pointer) continue;
                if (!_activePeers.Contains(message.From))
                {
                    // Allow the game's membership update to catch up with its room callback.
                    if ((Stopwatch.GetTimestamp() - message.ReceivedAt) / (double)Stopwatch.Frequency < 5)
                        _libraryMessages.Enqueue(message);
                    continue;
                }
                try
                {
                    if (message.Kind == "hello") HandleHello(message.From, message.Payload);
                    else HandleChunk(message.From, message.Payload);
                }
                catch (Exception e) { Plugin.L.LogWarning("Co-op library message rejected: " + e.Message); }
            }
        }

        private static void SendNextChunk()
        {
            if (_chunkQueue.Count == 0 || Time.unscaledTime < _nextChunkAt) return;
            RefreshMembers();
            int pending = _chunkQueue.Count;
            while (pending-- > 0)
            {
                string peer = _chunkQueue.Dequeue();
                if (!_activePeers.Contains(peer) || !_outgoingLibraries.TryGetValue(peer, out var outgoing)) continue;
                if (outgoing.Chunks == null)
                {
                    if (!outgoing.Preparation.IsCompleted) { _chunkQueue.Enqueue(peer); continue; }
                    if (outgoing.Preparation.IsFaulted || outgoing.Preparation.IsCanceled)
                    {
                        Plugin.L.LogWarning($"Co-op library: peer={peer} chunk preparation failed: {outgoing.Preparation.Exception?.GetBaseException().Message}");
                        _outgoingLibraries.Remove(peer);
                        continue;
                    }
                    outgoing.Chunks = outgoing.Preparation.GetAwaiter().GetResult(); // Already completed; never blocks Unity.
                }
                string text = outgoing.Chunks[outgoing.Next];
                Plugin.L.LogInfo($"Co-op songs chunk: peer={peer} index={outgoing.Next} total={outgoing.Chunks.Length} bytes={Encoding.UTF8.GetByteCount(text)}");
                if (SendSerialized("songs.chunk", text)) outgoing.Next++;
                if (outgoing.Next == outgoing.Chunks.Length)
                {
                    _outgoingLibraries.Remove(peer);
                    _sentLibraries[peer] = outgoing.Hash;
                }
                else _chunkQueue.Enqueue(peer);
                _nextChunkAt = Time.unscaledTime + 0.05f;
                return;
            }
        }

        private static void RemovePeer(string peer)
        {
            Peers.Remove(peer);
            PeerSongs.Remove(peer);
            _advertisements.Remove(peer);
            _incomingLibraries.Remove(peer);
            _outgoingLibraries.Remove(peer);
            _sentLibraries.Remove(peer);
            Plugin.L.LogInfo($"Co-op library: peer={peer} left; cached and partial data cleared");
        }

        private static void ClearRoomState()
        {
            if (_debugChunkBurst != null)
            {
                Plugin.L.LogWarning($"Co-op chunk burst: failed after {_debugChunkBurst.Sent}/{_debugChunkBurst.Count} messages: room closed");
                _debugChunkBurst = null;
            }
            Peers.Clear();
            PeerSongs.Clear();
            _activePeers.Clear();
            _advertisements.Clear();
            _incomingLibraries.Clear();
            _outgoingLibraries.Clear();
            _sentLibraries.Clear();
            _chunkQueue.Clear();
            _helloReplyPending = false;
            _helloAnnouncementPending = false;
            _nextHello = 0;
            _nextChunkAt = 0;
            _soloLogged = false;
        }

        private static void RefreshMembers()
        {
            var users = RebirthClient.Common.GlobalVariables.Social?._usersInRoom;
            if (users == null) return;
            string mine = MyAccount();
            var live = new HashSet<string>(StringComparer.Ordinal);
            foreach (var user in users)
                if (user != null && user.Id.ToString() != mine) live.Add(user.Id.ToString());
            foreach (var peer in _activePeers.Where(peer => !live.Contains(peer)).ToArray()) RemovePeer(peer);
            if (live.Any(peer => !_activePeers.Contains(peer))) _helloAnnouncementPending = true;
            _activePeers.Clear();
            _activePeers.UnionWith(live);
            if (live.Count == 0)
            {
                _nextHello = 0;
                _helloReplyPending = false;
                _helloAnnouncementPending = false;
                if (!_soloLogged) Plugin.L.LogInfo("Co-op hello: waiting for another player; no hello sent");
                _soloLogged = true;
            }
            else _soloLogged = false;
        }

        private static bool HasOtherPlayers()
        {
            try
            {
                var social = RebirthClient.Common.GlobalVariables.Social;
                return Room?.JoinStatus == RoomHandle.EJoinStatus.Joined &&
                    social?.IsInRoom == true && (social._usersInRoom?.Count ?? 0) >= 2;
            }
            catch { return false; }
        }

        private static void PumpDebugChunkBurst()
        {
            var burst = _debugChunkBurst;
            if (burst == null) return;
            try
            {
                if (Room == null || Room.Pointer != burst.Room || Room.JoinStatus != RoomHandle.EJoinStatus.Joined)
                    throw new InvalidOperationException("room closed");
                while (burst.Sent < burst.Count)
                {
                    if (!burst.Waiting)
                    {
                        string text = SongLibrarySnapshot.BuildDummyChunk(burst.Account, burst.Sent, burst.Count);
                        if (!SendSerialized("songs.chunk", text, out var completion, out var error))
                            throw new InvalidOperationException(error ?? "PublishRoomMessage failed");
                        burst.Pending = completion;
                        burst.Waiting = true;
                    }
                    var awaiter = burst.Pending.GetAwaiter();
                    // No pacing timer or sleep. Ready results continue in this loop; an actual pending
                    // API operation must finish before the next send so a failure can stop the burst.
                    if (!awaiter.IsCompleted) return;
                    var result = awaiter.GetResult();
                    if (result == null || !result.IsSuccess)
                        throw new InvalidOperationException(result == null ? "PublishRoomMessage returned no result" :
                            $"PublishRoomMessage failed: {result.ErrorCode}/{result.ServerCode} {result.ServerError}");
                    burst.Waiting = false;
                    burst.Sent++;
                    burst.Bytes += SongLibrarySnapshot.MaxChunkBytes;
                    Plugin.L.LogInfo($"Co-op chunk burst: sent {burst.Sent}/{burst.Count} bytes={SongLibrarySnapshot.MaxChunkBytes}");
                }
                Plugin.L.LogInfo($"Co-op chunk burst: done {burst.Count} messages total={burst.Bytes} bytes");
                _debugChunkBurst = null;
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning($"Co-op chunk burst: failed after {burst.Sent}/{burst.Count} messages: {e.Message}");
                _debugChunkBurst = null;
            }
        }

        public static void Tick()
        {
            try
            {
                if (Time.unscaledTime >= _nextPoll)
                {
                    _nextPoll = Time.unscaledTime + 1f;
                    RefreshLibrary();
                    var handle = RebirthClient.Common.GlobalVariables.Social?._roomHandle;
                    if (handle == null || handle.JoinStatus != RoomHandle.EJoinStatus.Joined)
                    {
                        if (_helloRoom != null) LogRoomDisconnected(null, "room-close-poll");
                        if (_helloRoom != null) Plugin.L.LogInfo("Co-op room: closed; hello retries and transfers stopped");
                        ClearRoomState();
                        Room = null;
                        _helloRoom = null;
                        _lastState = null;
                        while (_libraryMessages.TryDequeue(out _)) { }
                        return;
                    }
                    string id = handle.RoomId.ToString();
                    bool justJoined = _helloRoom != id;
                    if (justJoined)
                    {
                        ClearRoomState();
                        _helloRoom = id;
                        Plugin.L.LogInfo($"Co-op room: joined {id}");
                    }
                    Room = handle;
                    if (justJoined)
                    {
                        GetRoomDiagnostics(handle, joining: true);
                        if (DebugChunkBurstCount.Value > 0)
                            _debugChunkBurst = new DebugChunkBurst { Room = handle.Pointer, Account = MyAccount(), Count = DebugChunkBurstCount.Value };
                    }
                    RefreshMembers();
                    string state = $"state={Room.GetRoomState()} type={Room.GetGameplayType()} mode={Room.GetGameplayMode()} song={Room.GetSongSelected()} venue={Room.GetVenue()}";
                    if (state != _lastState) { _lastState = state; Log(state); _chatter.Clear(); }
                    if (justJoined && DebugHelloDummyBytes.Value > 0)
                    {
                        SendHello(false, debugJoinProbe: true);
                        _helloAnnouncementPending = false;
                        _nextHello = HasOtherPlayers() ? Time.unscaledTime + 10f : 0;
                        return;
                    }
                }
                if (!HasOtherPlayers()) { _nextHello = 0; return; }
                if (!_libraryMessages.IsEmpty) RefreshMembers();
                DrainLibraryMessages();
                if (_helloReplyPending)
                {
                    _helloReplyPending = false;
                    _helloAnnouncementPending = false;
                    SendHello(true);
                    return;
                }
                if (_helloAnnouncementPending || (Peers.Count == 0 && Time.unscaledTime >= _nextHello))
                {
                    _helloAnnouncementPending = false;
                    SendHello(false);
                    _nextHello = Peers.Count == 0 ? Time.unscaledTime + 10f : 0;
                    return;
                }
                SendNextChunk();
            }
            catch (Exception e) { Log("poll failed: " + e.Message); }
            finally { PumpDebugChunkBurst(); }
        }

        private static string Trim(string s, int n) => s == null ? "" : s.Length <= n ? s : s.Substring(0, n) + "...";
    }
}
