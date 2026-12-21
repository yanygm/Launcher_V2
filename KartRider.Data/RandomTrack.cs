using ExcData;
using KartRider.Common.Utilities;
using Profile;
using RiderData;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using KartRider.Logging;

namespace KartRider
{
    public class Track
    {
        public uint hash { get; set; }
        public string ID { get; set; }
        public string Name { get; set; }
        public string gameType { get; set; }
        public bool basicAi { get; set; }
        public int Length { get; set; }

        /// <summary>客户端 track@zz 里的 isOnlyItemTrack：只能用于道具赛。</summary>
        public bool onlyItem { get; set; }

        /// <summary>客户端 trackLocale 里的 blocked：仍然保存进 TrackList，但不会进入随机池。</summary>
        public bool blocked { get; set; }

        /// <summary>客户端里没有这张图的资源（track 目录 / 反向文件都没有）：不进随机池。</summary>
        public bool missing { get; set; }

        /// <summary>
        /// 客户端 trackLocale 里没有本地化名称、只能拿 ID 兜底的赛道。
        /// 这类图大概率客户端资源不完整（实测 transFormer_I01 会让 5 个客户端同时崩溃），不进随机池。
        /// </summary>
        public bool nameFallback { get; set; }
    }

    public class RandomTrack
    {
        public static Dictionary<uint, Track> TrackList = new Dictionary<uint, Track>();

        /// <summary>客户端 LPK 里实际存在的地图目录（track/xxx、track_/xxx 两种写法都收）。</summary>
        public static readonly HashSet<string> AvailableTrackFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>带 track_rvs.1s / track_crz.1s 的地图目录（反方向 / 疯狂变体用）。</summary>
        public static readonly HashSet<string> RvsFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public static readonly HashSet<string> CrzFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>遍历 LPK 文件时顺便登记地图资源（由 Rho 在 Data 加载阶段调用）。</summary>
        public static void NoteTrackFile(string fullName)
        {
            if (string.IsNullOrEmpty(fullName)) return;
            // 该函数按 LPK 记录逐条调用（十万级），用 Span 逐段扫描，避免 Replace + Split 的数组与子串分配
            ReadOnlySpan<char> path = fullName.AsSpan();
            int lastSep = path.LastIndexOfAny('/', '\\');
            ReadOnlySpan<char> file = lastSep >= 0 ? path.Slice(lastSep + 1) : path;

            int start = 0;
            while (start < path.Length)
            {
                int end = start;
                while (end < path.Length && path[end] != '/' && path[end] != '\\') end++;
                ReadOnlySpan<char> seg = path.Slice(start, end - start);
                if (seg.Equals("track", StringComparison.OrdinalIgnoreCase)
                    || seg.StartsWith("track_", StringComparison.OrdinalIgnoreCase))
                {
                    int nextStart = end + 1;
                    int nextEnd = nextStart;
                    while (nextEnd < path.Length && path[nextEnd] != '/' && path[nextEnd] != '\\') nextEnd++;
                    if (nextEnd > nextStart)
                    {
                        ReadOnlySpan<char> folderSpan = path.Slice(nextStart, nextEnd - nextStart);
                        if (folderSpan.IndexOf('_') >= 0)
                        {
                            string folder = folderSpan.ToString();
                            AvailableTrackFolders.Add(folder);
                            if (file.Equals("track_rvs.1s", StringComparison.OrdinalIgnoreCase)) RvsFolders.Add(folder);
                            else if (file.Equals("track_crz.1s", StringComparison.OrdinalIgnoreCase)) CrzFolders.Add(folder);
                            return;
                        }
                    }
                }
                start = end + 1;
            }
        }

        /// <summary>
        /// 这张图是不是反方向图（ID 以 `_rvs` 结尾）。
        /// 反向图由客户端 trackLocale 的 `track_rvs` 节点派生：ID = `{refId}_rvs`，名字带 `[反]` 前缀。
        /// 道具侧唯一用途：反向图里大魔王(2) 要换成 R博士(23)（见 `ItemRule.ReverseConvert`）。
        /// </summary>
        public static bool IsReverseTrack(uint trackHash)
        {
            return TrackList.TryGetValue(trackHash, out Track t)
                && !string.IsNullOrEmpty(t.ID)
                && t.ID.EndsWith("_rvs", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>这张图在客户端里有没有资源（含反向/疯狂变体）。</summary>
        public static bool HasClientResources(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            if (AvailableTrackFolders.Contains(id)) return true;
            if (id.EndsWith("_rvs", StringComparison.OrdinalIgnoreCase))
            {
                return RvsFolders.Contains(id.Substring(0, id.Length - 4));
            }
            if (id.EndsWith("_crz", StringComparison.OrdinalIgnoreCase))
            {
                return CrzFolders.Contains(id.Substring(0, id.Length - 4));
            }
            return false;
        }
        public static XDocument randomTrack = new XDocument();
        public static Dictionary<uint, string> RandomName = new Dictionary<uint, string> { { 0, "全部随机" }, { 1, "专业竞速随机" }, { 3, "人气随机（极易）" }, { 4, "人气随机（简单）" }, { 5, "人气随机（普通）" }, { 6, "人气随机（困难）" }, { 7, "人气随机（极难）" }, { 8, "新图随机" }, { 30, "反方向随机" }, { 40, "竞速随机" } };

        public static string GameTrack = "village_R01";

        // track@zz.xml 与 trackLocale@{regionCode}.xml 的内容是重复的（前者带 gameType/仅道具标记，后者带名称/basicAi），
        // 这里用 地图 ID -> hash 的索引做二次去重，保证同一张地图在 TrackList 里只会保存一份。
        private static readonly Dictionary<string, uint> _trackIdIndex = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);

        // 客户端里 refId 派生的地图 ID 后缀
        private static readonly string[] VariantSuffixes = new[] { "_crz", "_rvs" };

        /// <summary>
        /// 把一张地图（含 refId 派生的变体）合并进 TrackList：
        /// hash 相同或 ID 相同（忽略大小写）的条目不会重复添加，只会补齐缺失的字段。
        /// </summary>
        public static void AddTrack(string trackIdentifier, string name, string gameType = null, bool basicAi = false, bool onlyItem = false, bool blocked = false, int length = 0)
        {
            if (string.IsNullOrWhiteSpace(trackIdentifier)) return;
            string id = trackIdentifier.Trim();
            uint hash = Adler32Helper.GenerateAdler32_UNICODE(id, 0);
            if (hash == 0) return;

            if (_trackIdIndex.TryGetValue(id, out uint indexedHash) && TrackList.TryGetValue(indexedHash, out Track indexed))
            {
                MergeTrack(indexed, name, gameType, basicAi, onlyItem, blocked, length);
                return;
            }

            if (TrackList.TryGetValue(hash, out Track existing))
            {
                // hash 相同但 ID 不同（Adler32 碰撞）：不新增重复条目，只补齐空字段
                MergeTrack(existing, name, gameType, basicAi, onlyItem, blocked, 0);
                _trackIdIndex[id] = hash;
                return;
            }

            Track track = new Track
            {
                hash = hash,
                ID = id,
                Name = string.IsNullOrWhiteSpace(name) ? string.Empty : name.Trim(),
                gameType = gameType == null ? string.Empty : gameType,
                basicAi = basicAi,
                onlyItem = onlyItem,
                blocked = blocked,
                Length = length
            };
            TrackList.Add(hash, track);
            _trackIdIndex[id] = hash;

            // 基础地图的 gameType 确定后，把之前已登记但 gameType 为空的 _crz / _rvs 变体补上
            ApplyGameTypeToVariants(track);
        }

        /// <summary>按地图 ID 查询 gameType（查不到返回空字符串）。</summary>
        public static string GetTrackGameType(string trackIdentifier)
        {
            if (string.IsNullOrWhiteSpace(trackIdentifier)) return string.Empty;
            string id = trackIdentifier.Trim();
            if (_trackIdIndex.TryGetValue(id, out uint indexedHash) && TrackList.TryGetValue(indexedHash, out Track indexed))
            {
                return indexed.gameType ?? string.Empty;
            }
            uint hash = Adler32Helper.GenerateAdler32_UNICODE(id, 0);
            return TrackList.TryGetValue(hash, out Track track) ? track.gameType ?? string.Empty : string.Empty;
        }

        internal static int GetTrackLength(uint hash)
        {
            if (!TrackList.TryGetValue(hash, out Track track)) return 0;
            if (track.Length > 0) return track.Length;
            foreach (string suffix in VariantSuffixes)
            {
                if (track.ID.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                    && _trackIdIndex.TryGetValue(track.ID[..^suffix.Length], out uint baseHash)
                    && TrackList.TryGetValue(baseHash, out Track baseTrack))
                {
                    return baseTrack.Length;
                }
            }
            return 0;
        }

        private static void MergeTrack(Track track, string name, string gameType, bool basicAi, bool onlyItem, bool blocked, int length)
        {
            if (track == null) return;
            if (length > 0) track.Length = length;
            if (!string.IsNullOrWhiteSpace(name)) track.Name = name.Trim();
            if (!string.IsNullOrWhiteSpace(gameType))
            {
                track.gameType = gameType;
                ApplyGameTypeToVariants(track);
            }
            // 两份文件都可能带这些标记，取并集，避免后读到的文件把标记覆盖掉
            track.basicAi |= basicAi;
            track.onlyItem |= onlyItem;
            track.blocked |= blocked;
        }

        /// <summary>
        /// 所有赛道数据加载完成后收尾：缺名称的用 ID 兜底（否则会被随机池过滤掉，表现为“新赛道没读到”）。
        /// </summary>
        public static void FinalizeTrackList()
        {
            int noName = 0;
            int noGameType = 0;
            foreach (Track track in TrackList.Values)
            {
                if (string.IsNullOrWhiteSpace(track.Name))
                {
                    track.Name = track.ID ?? string.Empty;
                    track.nameFallback = true;   // 没有本地化名字：不进随机池
                    noName++;
                }
                if (string.IsNullOrWhiteSpace(track.gameType))
                {
                    noGameType++;
                }
            }
            int noRes = 0;
            foreach (Track track in TrackList.Values)
            {
                if (track.blocked) continue;
                if (!HasClientResources(track.ID))
                {
                    track.missing = true;
                    noRes++;
                }
            }
            Log.Info($"[Track] TrackList 收尾：共 {TrackList.Count} 条，{noName} 条无名称（已用 ID 兜底，不进随机池），{noGameType} 条缺少 gameType，{noRes} 条客户端缺资源（不进随机池）");
        }

        private static void ApplyGameTypeToVariants(Track track)
        {
            if (track == null || string.IsNullOrEmpty(track.ID) || string.IsNullOrWhiteSpace(track.gameType)) return;
            foreach (string suffix in VariantSuffixes)
            {
                if (_trackIdIndex.TryGetValue(track.ID + suffix, out uint variantHash) &&
                    TrackList.TryGetValue(variantHash, out Track variant) &&
                    string.IsNullOrWhiteSpace(variant.gameType))
                {
                    variant.gameType = track.gameType;
                }
            }
        }

        public static string GetTrackName(uint trackId)
        {
            if (RandomName.ContainsKey(trackId))
            {
                return RandomName[trackId];
            }
            else if (TrackList.ContainsKey(trackId))
            {
                return TrackList[trackId].Name;
            }
            else
            {
                return trackId.ToString();
            }
        }

        public static uint GetHash(string trackName)
        {
            var sourceList = TrackList.Values.Select(t => t.Name).ToList();
            if (string.IsNullOrEmpty(trackName) || sourceList == null)
                return 0;

            // 优先精确匹配
            var exactMatch = sourceList.FirstOrDefault(s => s == trackName);
            if (!string.IsNullOrEmpty(exactMatch))
            {
                return TrackList.Keys.FirstOrDefault(k => TrackList[k].Name == exactMatch);
            }

            var scored = sourceList
                .Where(s => !string.IsNullOrEmpty(s))
                .Select(s => new
                {
                    Str = s,
                    // 子串匹配得分
                    SubstringScore = s.Contains(trackName) ? (double)trackName.Length / s.Length : 0,
                    // 前缀匹配得分
                    PrefixScore = s.StartsWith(trackName) ? 1.0 : (s.StartsWith(trackName.Substring(0, Math.Min(trackName.Length, 2))) ? 0.8 : 0),
                    // 最长公共子序列得分（考虑顺序）
                    LcseqScore = CalculateLCSeqScore(s, trackName),
                    // 字符包含得分（基础分）
                    ContainScore = (double)s.Count(c => trackName.Contains(c)) / s.Length
                })
                .Select(x => new
                {
                    x.Str,
                    // 综合得分：子串/前缀匹配最高优先，其次是顺序匹配，最后是字符包含
                    Similarity = Math.Max(Math.Max(x.SubstringScore, x.PrefixScore), Math.Max(x.LcseqScore, x.ContainScore))
                })
                .Where(x => x.Similarity > 0.3) // 提高阈值，过滤低相似度
                .ToList();

            if (!scored.Any()) return 0;

            string name = scored.OrderByDescending(x => x.Similarity).First().Str;
            return TrackList.Keys.FirstOrDefault(k => TrackList[k].Name == name);
        }

        /// <summary>
        /// 计算最长公共子序列得分（考虑字符顺序）
        /// </summary>
        private static double CalculateLCSeqScore(string source, string target)
        {
            int m = source.Length;
            int n = target.Length;
            int[,] dp = new int[m + 1, n + 1];

            for (int i = 1; i <= m; i++)
            {
                for (int j = 1; j <= n; j++)
                {
                    if (source[i - 1] == target[j - 1])
                        dp[i, j] = dp[i - 1, j - 1] + 1;
                    else
                        dp[i, j] = Math.Max(dp[i - 1, j], dp[i, j - 1]);
                }
            }

            int lcsLength = dp[m, n];
            // 得分 = LCS长度 / 较长字符串长度
            return (double)lcsLength / Math.Max(m, n);
        }

        private static readonly Dictionary<byte, string> RandomGameTypes = new()
        {
            [0] = "speed",
            [1] = "item",
        };

        private static readonly Dictionary<uint, (string Default, string Item)> RandomTrackSets = new()
        {
            [0] = ("all", null),
            [1] = ("clubSpeed", "clubItem"),
            [3] = ("hot1", null),
            [4] = ("hot2", null),
            [5] = ("hot3", null),
            [6] = ("hot4", null),
            [7] = ("hot5", null),
            [8] = ("new", null),
            [23] = ("crazy", null),
            [30] = ("reverse", null),
            [40] = ("speedAll", null),
        };

        internal sealed class TrackCycle
        {
            private readonly HashSet<uint> _used = new();
            private uint _lastTrack;

            public uint Pick(List<uint> pool)
            {
                var remaining = pool.Where(track => !_used.Contains(track)).ToList();
                if (remaining.Count == 0)
                {
                    _used.Clear();
                    remaining.AddRange(pool);
                }
                // 池里有多张图时，下一轮首张避开上一轮末张。
                if (remaining.Count > 1) remaining.Remove(_lastTrack);
                return remaining[Random.Shared.Next(remaining.Count)];
            }

            public void MarkPlayed(uint track)
            {
                _used.Add(track);
                _lastTrack = track;
            }
        }

        // 每个房间或计时会话单独持有；不同随机池各自保留抽图进度。
        internal sealed class Rotation
        {
            private readonly Dictionary<(string GameType, string TrackSet, bool Ai), TrackCycle> _cycles = new();

            public uint Next((string GameType, string TrackSet, bool Ai) key, List<uint> pool)
            {
                lock (_cycles)
                {
                    if (!_cycles.TryGetValue(key, out var cycle))
                    {
                        cycle = new TrackCycle();
                        _cycles.Add(key, cycle);
                    }

                    uint selected = cycle.Pick(pool);
                    cycle.MarkPlayed(selected);
                    return selected;
                }
            }
        }

        internal static uint GetRandomTrack(Rotation rotation, byte gameTypeCode, uint track, bool ai = false, string forceGameType = null, bool requireAiPath = false, bool excludeCrazy = false, bool speedOnly = false)
        {
            // 如果 TrackList 为空，直接返回默认 Track 的 hash，避免返回无效值
            if (TrackList == null || TrackList.Count == 0)
            {
                Log.Info($"[RandomTrack] Warning: TrackList is empty, returning default track: {GameTrack}");
                return Adler32Helper.GenerateAdler32_UNICODE(GameTrack, 0);
            }

            // 夺旗赛(flag)/死斗(death)：必须使用客户端对应类型的地图，
            // 否则客户端加载地图时找不到模式需要的对象会闪退。
            if (!string.IsNullOrEmpty(forceGameType))
            {
                return GetModeTrack(rotation, track, forceGameType, requireAiPath, excludeCrazy);
            }

            string gameType = RandomGameTypes.GetValueOrDefault(gameTypeCode, "speed");
            if (!RandomTrackSets.TryGetValue(track, out var trackSet))
            {
                if (TrackList.ContainsKey(track)) return track;

                Log.Info($"[RandomTrack] Warning: 未识别的随机模式 {track}，按全部随机处理");
                trackSet = RandomTrackSets[0];
            }

            string setName = gameType == "item" ? trackSet.Item ?? trackSet.Default : trackSet.Default;
            List<uint> pool = setName switch
            {
                "all" => GetAllTracks(gameType, ai, speedOnly, excludeCrazy),
                "speedAll" => GetSpeedTracks(ai),
                _ => GetConfiguredTracks(gameType, setName, ai),
            };
            if (pool.Count > 0) return rotation.Next((gameType, setName, ai), pool);

            Log.Info($"[RandomTrack] {gameType}/{setName} 没有可用赛道（AI={ai}），回退默认地图 {GameTrack}");
            return Adler32Helper.GenerateAdler32_UNICODE(GameTrack, 0);
        }

        private static List<uint> GetAllTracks(string gameType, bool ai, bool speedOnly, bool excludeCrazy)
        {
            bool speed = gameType == "speed";
            var candidates = TrackList.Values
                .Where(t => t.gameType == gameType || (speed && t.gameType == "item"))
                .Where(t => !string.IsNullOrEmpty(t.ID) && !string.IsNullOrEmpty(t.Name));
            if (ai)
            {
                var aiTracks = candidates.Where(t => t.basicAi).ToList();
                if (aiTracks.Count > 0) candidates = aiTracks;
            }

            candidates = candidates.Where(t => !t.blocked && !t.missing && !t.nameFallback && (!speed || !t.onlyItem));
            if (speed && speedOnly)
            {
                candidates = candidates.Where(t => t.gameType == "speed");
            }
            else if (speed && excludeCrazy)
            {
                var crazy = new HashSet<uint>(GetRandomTracksFromXml("item", "crazy"));
                candidates = candidates.Where(t => !crazy.Contains(t.hash));
            }
            return candidates.Select(t => t.hash).ToList();
        }

        private static List<uint> GetSpeedTracks(bool ai)
        {
            var tracks = TrackList.Values.Where(t => t.gameType == "speed" && !t.blocked)
                .Where(t => !string.IsNullOrEmpty(t.ID) && !string.IsNullOrEmpty(t.Name));
            var selected = tracks.Where(t => !t.onlyItem && !t.missing && !t.nameFallback && (!ai || t.basicAi))
                .Select(t => t.hash).ToList();
            // 保留竞速随机在没有 AI 图时的回退池。
            return ai && selected.Count == 0 ? tracks.Select(t => t.hash).ToList() : selected;
        }

        private static List<uint> GetConfiguredTracks(string gameType, string setName, bool ai)
        {
            var tracks = GetRandomTracksFromXml(gameType, setName);
            if (!ai) return tracks;

            var aiTracks = tracks.Where(hash => TrackList.TryGetValue(hash, out Track track) && track.basicAi).ToList();
            return aiTracks.Count > 0 ? aiTracks : tracks;
        }

        /// <summary>该 hash 是否是客户端指定类型（flag/death）的地图。</summary>
        public static bool IsTrackOfGameType(uint hash, string gameType)
        {
            if (hash == 0 || string.IsNullOrEmpty(gameType)) return false;
            return TrackList.TryGetValue(hash, out Track track)
                && !track.missing
                && string.Equals(track.gameType, gameType, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>疯狂（crazy）赛道：客户端基于基础图派生的 _crz 变体。</summary>
        public static bool IsCrazyTrack(Track track)
        {
            return track != null
                && !string.IsNullOrEmpty(track.ID)
                && track.ID.EndsWith("_crz", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 挑战赛可用赛道：客户端 basicAi 标记为 true、gameType 为 item、且不是疯狂（_crz）赛道。
        /// （替代原 CampaignAiTracks 手工白名单）
        /// </summary>
        public static bool IsCampaignAiTrack(Track track)
        {
            return track != null
                && track.basicAi
                && string.Equals(track.gameType, "item", StringComparison.OrdinalIgnoreCase)
                && !IsCrazyTrack(track);
        }

        private static readonly Random Rng = new Random();

        /// <summary>
        /// AI 房固定地图：从 TrackList 里按模式抽一张 basicAi 的图。
        /// itemMode=true 取 gameType 为 item 的池，否则取 speed 的池；池为空返回 0。
        /// （替代原 AiTracks 手工白名单）
        /// </summary>
        public static uint PickBasicAiTrack(bool itemMode)
        {
            string gameType = itemMode ? "item" : "speed";
            List<Track> pool = TrackList.Values
                .Where(t => t.basicAi)
                .Where(t => string.Equals(t.gameType, gameType, StringComparison.OrdinalIgnoreCase))
                .Where(t => !t.blocked && !t.missing && !t.nameFallback)
                .Where(t => !string.IsNullOrEmpty(t.ID) && !string.IsNullOrEmpty(t.Name))
                .ToList();
            if (pool.Count == 0)
            {
                Log.Info($"[RandomTrack] Warning: TrackList 中没有 basicAi 的 {gameType} 图，AI 房无法固定地图");
                return 0;
            }
            uint hash = pool[Rng.Next(pool.Count)].hash;
            Log.Info($"[RandomTrack] AI 房地图池（{gameType}，basicAi）：{pool.Count} 张，抽中 {GetTrackName(hash)}");
            return hash;
        }

        /// <summary>
        /// 按模式限定地图类型抽图（flag/death）。
        /// Track 是具体地图时校验类型；0/随机模式则从该类型的地图池里随机。
        /// </summary>
        private static uint GetModeTrack(Rotation rotation, uint track, string gameType, bool requireAiPath, bool excludeCrazy)
        {
            if (track != 0 && IsTrackOfGameType(track, gameType))
            {
                return track;
            }
            if (track != 0 && TrackList.ContainsKey(track))
            {
                Log.Warn($"[RandomTrack] 所选地图 {track} 不是 {gameType} 类型，改为随机 {gameType} 地图");
            }

            // RP 道具池排除客户端归入 item 类型的疯狂图。
            HashSet<uint> crazy = excludeCrazy ? new HashSet<uint>(GetRandomTracksFromXml("item", "crazy")) : null;
            List<uint> pool = TrackList.Values
                .Where(t => string.Equals(t.gameType, gameType, StringComparison.OrdinalIgnoreCase))
                .Where(t => !t.blocked && !t.missing && !t.nameFallback && !string.IsNullOrEmpty(t.ID) && !string.IsNullOrEmpty(t.Name))
                // 反向图（名字带「[反]」）不放进 AI 模式的池子：客户端没有反向图的 AI 导航数据，
                // 抽到反向图时挑战赛的 AI 会站着不动（2026-11-17 实测 [反]太空 高速轨道）。
                .Where(t => !t.Name.StartsWith("[反]", StringComparison.Ordinal))
                // 挑战赛还要再过一层 AI 判定（客户端 basicAi 标记）：
                // 没 AI 导航数据的图，客户端画得出 AI 但 AI 不跑。
                .Where(t => !requireAiPath || IsCampaignAiTrack(t))
                .Where(t => crazy == null || !crazy.Contains(t.hash))
                .Select(t => t.hash)
                .ToList();
            if (crazy != null)
            {
                Log.Info($"[RandomTrack] RP 去 crazy：排除 {crazy.Count} 张疯狂图，{gameType} 池子剩 {pool.Count} 张");
            }
            if (pool.Count == 0)
            {
                Log.Warn($"[RandomTrack] 客户端数据里没有 {gameType} 类型地图，回退默认地图");
                return Adler32Helper.GenerateAdler32_UNICODE(GameTrack, 0);
            }

            uint selected = rotation.Next((gameType, null, requireAiPath), pool);
            Log.Info($"[RandomTrack] {gameType} 地图随机结果：{GetTrackName(selected)}");
            return selected;
        }

        /// <summary>
        /// 从 randomTrack XML 中获取指定 gameType / randomType 配置的赛道 hash 列表
        /// </summary>
        private static List<uint> GetRandomTracksFromXml(string gameType, string randomType)
        {
            XDocument doc = randomTrack;
            var TrackSet = doc.Descendants("RandomTrackSet")
                .FirstOrDefault(rts => (string)rts.Attribute("gameType") == gameType && (string)rts.Attribute("randomType") == randomType);

            List<string> availableTrackIds = new List<string>();

            if (TrackSet != null)
            {
                availableTrackIds = TrackSet.Descendants("track")
                    .Select(t => (string)t.Attribute("id"))
                    .Where(id => !string.IsNullOrEmpty(id))
                    .ToList();
            }
            else
            {
                var TrackList = doc.Descendants("RandomTrackList")
                    .FirstOrDefault(rts => (string)rts.Attribute("randomType") == randomType);
                if (TrackList != null)
                {
                    availableTrackIds = TrackList.Descendants("track")
                        .Select(t => (string)t.Attribute("id"))
                        .Where(id => !string.IsNullOrEmpty(id))
                        .ToList();
                }
            }

            // 获取这些 track 对应的 hash（集合里可能有重复项，先去掉）
            List<uint> hashes = availableTrackIds
                .Select(id => Adler32Helper.GenerateAdler32_UNICODE(id, 0))
                .Where(hash => hash != 0)
                .Distinct()
                .ToList();

            // 客户端集合里可能混着竞速/道具赛道：按房间模式过滤（过滤后为空则保留原集合）
            List<uint> filtered = hashes
                .Where(h => TrackList.TryGetValue(h, out Track track)
                            && !track.onlyItem
                            && !track.blocked
                            && (track.gameType == gameType || gameType == "speed" && track.gameType == "item"))
                .ToList();
            return filtered.Count > 0 ? filtered : hashes;
        }
    }
}
