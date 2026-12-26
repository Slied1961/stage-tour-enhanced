using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace StageTourEnhanced
{
    // Managed-only snapshot and wire format: no Unity or IL2CPP calls here.
    internal sealed class SongLibrarySnapshot
    {
        public const int Protocol = 2;
        public const int MaxChunkBytes = 32 * 1024;
        private readonly string[] _ids;
        private readonly string[] _encodedIds;
        private readonly int[] _encodedBytes;
        public int Count => _ids.Length;
        public string Hash { get; }

        public SongLibrarySnapshot(IEnumerable<string> ids)
        {
            _ids = ids.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToArray();
            Hash = HashSortedIds(_ids);
            _encodedIds = _ids.Select(id => JsonSerializer.Serialize(id)).ToArray();
            _encodedBytes = _encodedIds.Select(id => Encoding.UTF8.GetByteCount(id)).ToArray();
        }

        public static string HashIds(IEnumerable<string> ids) =>
            HashSortedIds(ids.OrderBy(id => id, StringComparer.Ordinal));

        private static string HashSortedIds(IEnumerable<string> ids) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", ids)))).ToLowerInvariant();

        public HashSet<string> CopyIds() => new(_ids, StringComparer.Ordinal);

        public JsonObject CreateHello(string version, bool reply) => new()
        {
            ["v"] = version, ["reply"] = reply, ["count"] = Count, ["hash"] = Hash,
        };

        private string ChunkPrefix(string account, string to, int index, int total) =>
            CreateChunkPrefix(account, to, Hash, Count, index, total);

        private static string CreateChunkPrefix(string account, string to, string hash, int count, int index, int total)
        {
            var header = new JsonObject
            {
                ["ste"] = "songs.chunk", ["p"] = Protocol, ["acct"] = account, ["to"] = to,
                ["hash"] = hash, ["count"] = count, ["index"] = index, ["total"] = total,
            }.ToJsonString();
            return header.Substring(0, header.Length - 1) + ",\"songs\":[";
        }

        public static string BuildDummyChunk(string account, int index, int total)
        {
            // Address the probe to ourselves so other clients never treat it as library data.
            string prefix = CreateChunkPrefix(account, account, new string('0', 64), total, index, total) + "\"custom_dummy_";
            const string suffix = "\"]}";
            int padding = MaxChunkBytes - Encoding.UTF8.GetByteCount(prefix + suffix);
            if (padding < 0) throw new InvalidOperationException("Dummy chunk metadata exceeds the byte limit");
            string text = prefix + new string('x', padding) + suffix;
            if (Encoding.UTF8.GetByteCount(text) != MaxChunkBytes)
                throw new InvalidOperationException("Dummy chunk payload is not exactly 32768 bytes");
            return text;
        }

        public string[] BuildChunks(string account, string to)
        {
            // Reserve the largest possible index/total fields before splitting. Final JSON is checked too.
            int budget = MaxChunkBytes - Encoding.UTF8.GetByteCount(ChunkPrefix(account, to, int.MaxValue, int.MaxValue) + "]}");
            if (budget < 0) throw new InvalidOperationException("Song chunk metadata exceeds the byte limit");
            var ranges = new List<(int Start, int End)>();
            int start = 0, used = 0;
            for (int i = 0; i < _encodedIds.Length; i++)
            {
                int bytes = _encodedBytes[i] + (i == start ? 0 : 1);
                if (used + bytes > budget && i > start)
                {
                    ranges.Add((start, i));
                    start = i;
                    used = 0;
                    bytes = _encodedBytes[i];
                }
                if (bytes > budget) throw new InvalidOperationException("One song ID exceeds the chunk byte limit");
                used += bytes;
            }
            ranges.Add((start, _encodedIds.Length)); // An empty library still has one complete chunk.
            var chunks = new string[ranges.Count];
            for (int i = 0; i < ranges.Count; i++)
            {
                var text = new StringBuilder(ChunkPrefix(account, to, i, ranges.Count));
                for (int j = ranges[i].Start; j < ranges[i].End; j++)
                {
                    if (j > ranges[i].Start) text.Append(',');
                    text.Append(_encodedIds[j]);
                }
                text.Append("]}");
                chunks[i] = text.ToString();
                if (Encoding.UTF8.GetByteCount(chunks[i]) > MaxChunkBytes)
                    throw new InvalidOperationException("Serialized song chunk exceeds the byte limit");
            }
            return chunks;
        }
    }

    internal enum SongChunkResult { Accepted, Duplicate, Complete, Invalid }

    // A partial list is never exposed through CoopNet.PeerSongs.
    internal sealed class IncomingSongLibrary
    {
        public string Hash { get; }
        public int Count { get; }
        private readonly Dictionary<int, string[]> _chunks = new();
        private int _total = -1;
        private int _receivedIds;

        public IncomingSongLibrary(string hash, int count) { Hash = hash; Count = count; }

        public SongChunkResult Add(JsonObject payload, out HashSet<string> completed)
        {
            completed = null;
            try
            {
                if (Encoding.UTF8.GetByteCount(payload.ToJsonString()) > SongLibrarySnapshot.MaxChunkBytes ||
                    payload["hash"]?.GetValue<string>() != Hash || payload["count"]?.GetValue<int>() != Count)
                    return SongChunkResult.Invalid;
                int index = payload["index"]!.GetValue<int>(), total = payload["total"]!.GetValue<int>();
                if (Count < 0 || total < 1 || total > Math.Max(1, Count) || index < 0 || index >= total ||
                    (_total != -1 && _total != total) || payload["songs"] is not JsonArray songs)
                    return SongChunkResult.Invalid;
                if (_chunks.ContainsKey(index)) return SongChunkResult.Duplicate;
                if (_receivedIds + songs.Count > Count) return SongChunkResult.Invalid;
                var ids = new string[songs.Count];
                for (int i = 0; i < ids.Length; i++)
                {
                    ids[i] = songs[i]?.GetValue<string>();
                    if (string.IsNullOrEmpty(ids[i])) return SongChunkResult.Invalid;
                }
                _total = total;
                _chunks[index] = ids;
                _receivedIds += ids.Length;
                if (_chunks.Count != total) return SongChunkResult.Accepted;
                var set = new HashSet<string>(_chunks.Values.SelectMany(chunk => chunk), StringComparer.Ordinal);
                if (set.Count != Count || SongLibrarySnapshot.HashIds(set) != Hash) return SongChunkResult.Invalid;
                completed = set;
                return SongChunkResult.Complete;
            }
            catch { return SongChunkResult.Invalid; }
        }
    }
}
