using KartRider.IO.Packet;
using KartRider.Logging;
using Profile;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace KartRider;

internal static class QuestProgress
{
    private sealed class PlayerProgress
    {
        public Dictionary<uint, QuestState> Quests { get; set; } = new();
        public Dictionary<string, long> TrackMileage { get; set; } = new();
        public List<QuestStockReward> StockRewards { get; set; } = new();
        public HashSet<ushort> Emblems { get; set; } = new();
        public SortedDictionary<long, uint> LucciRewards { get; set; } = new();
        public Dictionary<uint, int> PassPoints { get; set; } = new();
        public Dictionary<uint, HashSet<int>> PassRewardSteps { get; set; } = new();
        public Dictionary<string, List<MissionAttendance.Entry>> Attendance { get; set; } = new();
        public Dictionary<int, OnlineTimeEvent.Progress> OnlineTime { get; set; } = new();
        public Dictionary<string, byte> DuelLevels { get; set; } = new();
        public Dictionary<string, byte> DuelDifficultyRewardLevels { get; set; } = new();
        public HashSet<string> CompetitiveRewards { get; set; } = new();
        public long NextRewardId { get; set; } = FirstRewardId;
    }

    private sealed class QuestStockReward : RewardBox
    {
        public DateTime? ClaimStarted { get; set; }
    }

    private sealed class QuestState
    {
        public int Value { get; set; }
        public DateTime Cycle { get; set; }
        public DateTime UpdatedAt { get; set; }
        public DateTime CompletedAt { get; set; }
        public int CompletionCount { get; set; }
        public int RewardedCompletionCount { get; set; }
    }

    private sealed record Definition(uint Id, int Type, int Target, int Rank, string Restriction,
        uint Prerequisite, bool Daily, DateTime Start, DateTime End, uint[] Stocks, ushort Emblem,
        uint Lucci, uint PassSeason, int Points, bool OnlyCount);

    private readonly record struct Race(Track Track, int Length, string Mode, string Channel, int Riders,
        bool Multiplayer, bool Finished, int Rank, bool Won);

    internal static readonly object ProgressLock = new();
    // 奖励箱 ID 使用独立区间，与后台按时间戳生成的奖励 ID 分开。
    private const long FirstRewardId = 1L << 52;
    private const long EndRewardId = FirstRewardId + uint.MaxValue;
    private static Dictionary<string, string> restrictions = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<uint, XElement> passPresets = new();
    private static XDocument passRewardTable;
    private static XDocument passPointTable;
    private static int resetHour = 6;

    internal static void LoadRestrictions(XDocument document)
    {
        restrictions = document.Descendants("Restriction").SelectMany(node => node.Attributes())
            .GroupBy(attribute => attribute.Name.LocalName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Value, StringComparer.OrdinalIgnoreCase);
        resetHour = Math.Clamp((int?)document.Root?.Attribute("resetTime") ?? 6, 0, 23);
    }

    internal static void LoadPassPresets(XDocument document)
    {
        passPresets = document.Descendants("QuestItem").Where(node => uint.TryParse((string)node.Attribute("id"), out _))
            .GroupBy(node => (uint)node.Attribute("id")).ToDictionary(group => group.Key, group => group.First());
    }

    internal static void LoadPassRewards(XDocument document) => passRewardTable = document;
    internal static void LoadPassPoints(XDocument document) => passPointTable = document;

    private static int Number(string value) => int.TryParse(value, out int number) ? number : 0;
    private static uint Unsigned(string value) => uint.TryParse(value, out uint number) ? number : 0;

    private static Definition ReadDefinition(uint id, Func<string, string> get, DateTime start, DateTime end,
        uint passSeason = 0, int points = 0)
    {
        var stocks = (get("prizeStockId") ?? "").Split(',').Select(Unsigned).Where(stock => stock > 0).ToArray();
        ushort.TryParse(get("prizeEmblemId"), out ushort emblem);
        return new Definition(id, Number(get("type")), Number(get("achievementValue")), Number(get("rank")),
            get("restriction"), Unsigned(get("preClearQuestId")), string.Equals(get("resetCycle"), "daily", StringComparison.OrdinalIgnoreCase),
            start, end, stocks, emblem, Unsigned(get("prizeLucci")), passSeason, points,
            bool.TryParse(get("onlyCount"), out bool onlyCount) && onlyCount);
    }

    private static bool TryPeriod(string period, out DateTime start, out DateTime end, bool allowOpenBounds = false)
    {
        start = DateTime.MinValue;
        end = DateTime.MaxValue;
        var dates = period?.Split('~', StringSplitOptions.TrimEntries);
        if (dates?.Length != 2)
            return false;
        if (!(allowOpenBounds && dates[0] == "*")
            && !DateTime.TryParse(dates[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out start))
            return false;
        if (!(allowOpenBounds && dates[1] == "*")
            && !DateTime.TryParse(dates[1], CultureInfo.InvariantCulture, DateTimeStyles.None, out end))
            return false;
        return end >= start;
    }

    private static Dictionary<uint, Definition> GetDefinitions(DateTime now, bool includeEarlierPassSets = false)
    {
        var result = new Dictionary<uint, Definition>();
        if (GameSupport.QuestParams != null)
        {
            foreach (XmlElement element in GameSupport.QuestParams)
            {
                if (!uint.TryParse(element.GetAttribute("id"), out uint id)) continue;
                string period = element.GetAttribute("questDateTime");
                if (!TryPeriod(period, out DateTime start, out DateTime end, allowOpenBounds: true) && !string.IsNullOrWhiteSpace(period))
                    continue;
                result.TryAdd(id, ReadDefinition(id, element.GetAttribute, start, end));
            }
        }

        XElement pass = GameSupport.questInfo;
        if (pass == null || !TryPeriod((string)pass.Attribute("seasonPeriod"), out DateTime seasonStart, out DateTime seasonEnd)
            || now < seasonStart || now > seasonEnd)
            return result;

        uint seasonId = Unsigned((string)pass.Attribute("seasonId"));
        if (seasonId == 0) return result;
        string[] stepPoints = ((string)pass.Attribute("stepPoint") ?? "").Split(',');
        int firstSet = (now - seasonStart).Days / 7 * 7 + 1;
        foreach (XElement set in pass.Elements("QuestSet"))
        {
            int group = Number((string)set.Attribute("id"));
            if (group < (includeEarlierPassSets ? 1 : firstSet) || group >= firstSet + 7) continue;
            string[] presets = ((string)set.Attribute("presetList") ?? "").Split(',');
            for (int index = 0; index < presets.Length; index++)
            {
                if (!uint.TryParse($"1{seasonId}00{group:D2}{index + 1:D2}", out uint id)) continue;
                passPresets.TryGetValue((uint)Math.Max(0, Number(presets[index])), out XElement preset);
                int points = index < stepPoints.Length ? Math.Max(0, Number(stepPoints[index])) : 0;
                result.TryAdd(id, ReadDefinition(id, name => (string)preset?.Attribute(name), seasonStart, seasonEnd, seasonId, points));
            }
        }
        return result;
    }

    internal static void WriteList(uint userNo, OutPacket packet, bool logPanel = false)
    {
        DateTime now = DateTime.Now;
        var definitions = GetDefinitions(now);
        var progress = ReadProgress(userNo);
        packet.WriteInt(definitions.Count);
        foreach (Definition definition in definitions.Values.OrderBy(definition => definition.Id))
        {
            progress.Quests.TryGetValue(definition.Id, out QuestState state);
            bool sameCycle = state != null && state.Cycle == Cycle(definition, now);
            packet.WriteUInt(definition.Id);
            packet.WriteUInt(definition.Id);
            packet.WriteInt(sameCycle ? state.Value : 0);
            // 官服仅在每日任务完成后更新下一次可用时间；未完成的任务不能被写成等待明天重置。
            bool completed = state?.CompletionCount > 0 && state.CompletedAt != DateTime.MinValue;
            if (!definition.Daily) packet.WriteDateTime(DateTime.MinValue);
            else if (completed) packet.WriteDateTime(Cycle(definition, state.CompletedAt).AddDays(1));
            else packet.WriteInt(0);
            if (sameCycle && definition.Daily) packet.WriteDateTime(state.UpdatedAt);
            else packet.WriteInt(0);
            if (completed) packet.WriteDateTime(state.CompletedAt);
            else packet.WriteInt(0);
            packet.WriteInt(1);
            packet.WriteInt(state?.CompletionCount ?? 0);
            packet.WriteByte(0);
        }
        if (logPanel)
        {
            var active = definitions.Values.Where(definition => definition.Start <= now && now <= definition.End)
                .OrderBy(definition => definition.Id)
                .Select(definition => string.IsNullOrEmpty(definition.Restriction)
                    ? definition.Id.ToString() : $"{definition.Id}({definition.Restriction})");
            string activeIds = string.Join(", ", active);
            Log.Info($"[Quest] {PlayerIdentity.FindName(userNo)} 任务面板共回包 {definitions.Count} 条，当前有效：{(activeIds.Length == 0 ? "无" : activeIds)}");
        }
    }

    private static DateTime Cycle(Definition definition, DateTime now) =>
        definition.Daily ? now.AddHours(-resetHour).Date.AddHours(resetHour) : definition.Start;

    private static bool IssueReward(PlayerProgress progress, Definition definition, QuestState state)
    {
        // 旧存档只保留最后一次完成日期；只能追补有记录的那一次。
        if (definition.OnlyCount || definition.Target <= 0 || state == null
            || state.CompletionCount <= state.RewardedCompletionCount
            || state.CompletedAt == DateTime.MinValue || state.CompletedAt < definition.Start || state.CompletedAt > definition.End
            || (definition.Stocks.Length == 0 && definition.Emblem == 0 && definition.Lucci == 0 && definition.Points == 0))
            return false;

        foreach (uint stock in definition.Stocks) QueueStock(progress, stock);
        if (definition.Emblem != 0) progress.Emblems.Add(definition.Emblem);
        if (definition.Lucci != 0) progress.LucciRewards.Add(progress.NextRewardId++, definition.Lucci);
        if (definition.PassSeason != 0 && definition.Points > 0)
        {
            int previous = progress.PassPoints.GetValueOrDefault(definition.PassSeason);
            progress.PassPoints[definition.PassSeason] = (int)Math.Min(int.MaxValue, (long)previous + definition.Points);
        }
        state.RewardedCompletionCount = state.CompletionCount;
        return true;
    }

    private static void QueueStock(PlayerProgress progress, uint stock) =>
        progress.StockRewards.Add(new QuestStockReward { ID = progress.NextRewardId++, stockId = stock });

    private static IEnumerable<XElement> CurrentPassTracks(DateTime now) =>
        passRewardTable?.Descendants("kartPass").Where(pass =>
            TryPeriod((string)pass.Attribute("openPeriod"), out DateTime start, out DateTime end)
            && now >= start && now <= end).SelectMany(pass => pass.Elements("reward")) ?? Enumerable.Empty<XElement>();

    private static bool IssueFreePassSteps(PlayerProgress progress, DateTime now)
    {
        uint seasonId = Unsigned((string)GameSupport.questInfo?.Attribute("seasonId"));
        if (!TryPeriod((string)GameSupport.questInfo?.Attribute("seasonPeriod"), out DateTime start, out DateTime end)
            || now < start || now > end || progress.PassPoints.GetValueOrDefault(seasonId) <= 0)
            return false;
        int points = progress.PassPoints[seasonId];
        XElement free = CurrentPassTracks(now).FirstOrDefault(track =>
            (string)track.Attribute("passType") == "normal" && track.Attribute("itemId") == null);
        string pointType = (string)free?.Attribute("pointType");
        XElement thresholds = passPointTable?.Descendants("kartPassPoint").FirstOrDefault(node =>
            (string)node.Attribute("type") == pointType);
        if (free == null || thresholds == null) return false;
        var requiredPoints = thresholds.Elements("step")
            .Where(node => int.TryParse((string)node.Attribute("point"), out int required) && required >= 0)
            .GroupBy(node => Number((string)node.Attribute("index")))
            .ToDictionary(group => group.Key, group => Number((string)group.First().Attribute("point")));
        if (!progress.PassRewardSteps.TryGetValue(seasonId, out var granted))
            progress.PassRewardSteps[seasonId] = granted = new HashSet<int>();
        bool changed = false;
        foreach (XElement step in free.Elements("step"))
        {
            int index = Number((string)step.Attribute("index"));
            uint stock = Unsigned((string)step.Attribute("stockId"));
            if (index <= 0 || stock == 0 || !requiredPoints.TryGetValue(index, out int required)
                || required > points || !granted.Add(index)) continue;
            QueueStock(progress, stock);
            changed = true;
        }
        return changed;
    }

    internal static void WritePassStatus(uint userNo, OutPacket packet)
    {
        var progress = ReadProgress(userNo);
        DateTime now = DateTime.Now;
        uint seasonId = Unsigned((string)GameSupport.questInfo?.Attribute("seasonId"));
        int points = TryPeriod((string)GameSupport.questInfo?.Attribute("seasonPeriod"), out DateTime start, out DateTime end)
            && now >= start && now <= end ? progress.PassPoints.GetValueOrDefault(seasonId) : 0;
        var tracks = CurrentPassTracks(now).Select(track => (string)track.Attribute("passType")).ToHashSet();
        // PrKartPassInitPacket：结果、条数、[类型 byte、保留 int、积分 int]。
        packet.WriteInt(0);
        packet.WriteInt(1 + (tracks.Contains("special") ? 1 : 0) + (tracks.Contains("event") ? 1 : 0));
        packet.WriteByte(0);
        packet.WriteInt(0);
        packet.WriteInt(tracks.Contains("event") && !tracks.Contains("normal") ? 0 : points);
        if (tracks.Contains("special"))
        {
            packet.WriteByte(3);
            packet.WriteInt(0);
            packet.WriteInt(0);
        }
        if (tracks.Contains("event"))
        {
            packet.WriteByte(5);
            packet.WriteInt(0);
            packet.WriteInt(tracks.Contains("normal") ? 0 : points);
        }
    }

    internal static IEnumerable<ushort> GetEmblems(uint userNo) => ReadProgress(userNo).Emblems;

    internal static IEnumerable<RewardBox> GetStockRewards(uint userNo) =>
        ReadProgress(userNo, issueCompetitiveRewards: true).StockRewards.Where(reward => reward.ClaimStarted == null);

    internal static void CollectCompetitiveRewards(uint userNo) =>
        ReadProgress(userNo, issueCompetitiveRewards: true);

    internal static OnlineTimeEvent.Progress UpdateOnlineTime(uint userNo, OnlineTimeEvent.Activity activity, long elapsed) =>
        UpdateOnlineTime(userNo, activity, elapsed, null, out _);

    internal static OnlineTimeEvent.Progress UpdateOnlineTime(uint userNo, OnlineTimeEvent.Activity activity, long elapsed,
        OnlineTimeEvent.Step claim, out uint stock)
    {
        stock = 0;
        lock (ProgressLock)
        {
            string nickname = PlayerIdentity.FindName(userNo);
            try
            {
                string path = GetPath(userNo);
                if (path == null) return null;
                var data = Load(path);
                if (!data.OnlineTime.TryGetValue(activity.Id, out var progress))
                    data.OnlineTime[activity.Id] = progress = new OnlineTimeEvent.Progress();
                if (progress?.Claimed == null) throw new JsonException("累计在线存档无效");
                long previous = progress.OnlineTicks;
                long cap = activity.Steps[^1].Target / 15 * TimeSpan.TicksPerMinute;
                progress.OnlineTicks = Math.Min(cap, Math.Max(0, previous) + elapsed);
                bool awarded = false;
                if (claim != null && progress.Points >= claim.Target)
                {
                    if (progress.Claimed.Contains(claim.Id))
                        stock = claim.Stock;
                    else if (Stock.TryGet(claim.Stock, out var items) && items != null
                        && items.Any(item => !ItemBlacklist.IsBlocked(item.itemCatId, item.itemId)))
                    {
                        QueueStock(data, claim.Stock);
                        progress.Claimed.Add(claim.Id);
                        awarded = true;
                    }
                    else
                        Log.Warn($"[在线活动] {activity.Id} 第 {claim.Id} 档商品 {claim.Stock} 不可发放");
                }
                if (awarded || previous != progress.OnlineTicks) Save(path, data);
                if (awarded)
                {
                    stock = claim.Stock;
                    Log.Info($"[在线活动] {nickname} 领取 {activity.Id} 第 {claim.Id} 档，奖励 {stock} 已入箱");
                }
                return progress;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                stock = 0;
                Log.Warn($"[在线活动] {nickname} 保存进度失败: {ex.Message}");
                return null;
            }
        }
    }

    internal static (uint Stock, List<MissionAttendance.Entry> Entries) UpdateAttendance(uint userNo, string eventKey,
        Func<List<MissionAttendance.Entry>, List<uint>, uint> update)
    {
        lock (ProgressLock)
        {
            string nickname = PlayerIdentity.FindName(userNo);
            try
            {
                string path = GetPath(userNo);
                if (path == null) return (0, new());
                var progress = Load(path);
                if (!progress.Attendance.TryGetValue(eventKey, out var entries))
                    progress.Attendance[eventKey] = entries = new List<MissionAttendance.Entry>();
                var rewards = new List<uint>();
                uint stock = update(entries, rewards);
                if (rewards.Count > 0)
                {
                    foreach (uint reward in rewards) QueueStock(progress, reward);
                    Save(path, progress);
                    Log.Info($"[签到] {nickname} {eventKey} 奖励入箱：{string.Join(", ", rewards)}");
                }
                return (stock, entries);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Warn($"[签到] {nickname} 保存签到失败: {ex.Message}");
                return (0, ReadProgress(userNo).Attendance.GetValueOrDefault(eventKey) ?? new());
            }
        }
    }

    internal static Dictionary<string, byte> GetDuelLevels(uint userNo) => ReadProgress(userNo).DuelLevels;

    internal static byte? CompleteDuel(uint userNo, TimeAttack.DuelAttempt attempt, DateTime now)
    {
        var period = attempt.Period;
        if (!TimeAttack.GetDuelPeriods(now).Any(active => active.Key == period.Key))
            return 0;

        lock (ProgressLock)
        {
            try
            {
                string path = GetPath(userNo);
                if (path == null) return 0;
                var progress = Load(path);
                byte level = progress.DuelLevels.GetValueOrDefault(period.Key);
                if (level != attempt.Level || level >= period.Missions.Length || level == byte.MaxValue)
                    return level;

                // 旧 TrainingMission.json 没有周期，不用于恢复任何一期的等级。
                var stocks = period.Missions[level].Elements("reward")
                    .Where(reward => (string)reward.Attribute("type") == "1")
                    .Select(reward => Unsigned((string)reward.Attribute("value")))
                    .Where(stock => stock > 0).ToArray();
                foreach (uint stock in stocks)
                    QueueStock(progress, stock);
                progress.DuelLevels[period.Key] = ++level;
                IssueDuelDifficultyRewards(progress, period);
                Save(path, progress);
                Log.Info($"[赛道对决] {userNo} {period.Key} 第 {level} 关完成，奖励入箱：{string.Join(", ", stocks)}");
                return level;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Warn($"[赛道对决] {userNo} 保存失败: {ex.Message}");
                return null;
            }
        }
    }

    private static bool IssueDuelDifficultyRewards(PlayerProgress progress, TimeAttack.DuelPeriod period)
    {
        string key = period.Key;
        int completed = Math.Min(progress.DuelLevels.GetValueOrDefault(key), period.Missions.Length);
        int rewarded = progress.DuelDifficultyRewardLevels.GetValueOrDefault(key);
        if (rewarded >= completed) return false;

        for (int stage = rewarded; stage < completed; stage++)
        {
            // 对决列表和结算均使用难度 0，对应配置中的第一档。
            var difficulty = period.Missions[stage].Element("difficulty");
            if ((string)difficulty?.Attribute("rewardType") != "1") continue;
            uint stock = Unsigned((string)difficulty.Attribute("rewardValue"));
            if (stock > 0)
                QueueStock(progress, stock);
        }
        progress.DuelDifficultyRewardLevels[key] = (byte)completed;
        return true;
    }

    internal static bool? ClaimStockReward(SessionGroup session, long id, uint stock)
    {
        if (id < FirstRewardId || id >= EndRewardId) return null;
        lock (ProgressLock)
        {
            string nickname = PlayerIdentity.FindName(session.UserNo);
            try
            {
                string path = GetPath(session.UserNo);
                var progress = Load(path);
                var reward = progress.StockRewards.Find(entry => entry.ID == id && entry.stockId == stock);
                if (reward == null) return false;
                if (reward.ClaimStarted != null)
                {
                    Log.Warn($"[Quest] {nickname} 奖励 {id} 已开始发放，等待核对库存");
                    return false;
                }
                if (!Stock.TryGet(stock, out var items) || items == null
                    || !items.Any(item => !ItemBlacklist.IsBlocked(item.itemCatId, item.itemId)))
                {
                    Log.Warn($"[Quest] {nickname} 奖励 {id} 无可发放的商品数据（stockId={stock}）");
                    return false;
                }
                var files = FileName.Load(session.UserNo);
                bool AddsPermanentKart(item rewardItem) => rewardItem.itemCatId == 3 && rewardItem.expireDay == 0;
                if ((items.Any(AddsPermanentKart) && File.Exists(files.NewKart_LoadFile)
                        && JsonHelper.DeserializeNoBom<List<NewKart>>(files.NewKart_LoadFile) == null)
                    || (items.Any(rewardItem => !AddsPermanentKart(rewardItem)) && File.Exists(files.NewItem_LoadFile)
                        && JsonHelper.DeserializeNoBom<List<NewItem>>(files.NewItem_LoadFile) == null))
                {
                    Log.Warn($"[Quest] {nickname} 库存读取失败，奖励 {id} 保留在奖励箱");
                    return false;
                }

                // 库存写入可能涉及车辆、道具等多个文件。先持久化领取锁定，重启也不重发不确定的批次。
                reward.ClaimStarted = DateTime.Now;
                Save(path, progress);
                Stock.GetStockItem(session, stock);
                progress.StockRewards.Remove(reward);
                Save(path, progress);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Warn($"[Quest] {nickname} 领取奖励 {id}（stockId={stock}）失败: {ex.Message}");
                return false;
            }
        }
    }

    internal static void RecordRound(GameRoom room, uint trackHash, RoomMember[] members,
        IReadOnlyDictionary<int, uint> times, IReadOnlyDictionary<int, int> ranking, int startedPlayerCount, byte winnerTeam)
    {
        RandomTrack.TrackList.TryGetValue(trackHash, out Track track);
        int length = RandomTrack.GetTrackLength(trackHash);
        string mode = room.ModeByte switch
        {
            1 => "SpeedIndi", 2 => "ItemIndi", 3 => "SpeedTeam", 4 => "ItemTeam",
            7 => "FlagTeam", 8 => "FlagIndi", 17 => "BattleTeam",
            27 => "BokbulbokItemIndi", 28 => "BokbulbokItemTeam",
            29 => "BokbulbokSpeedIndi", 30 => "BokbulbokSpeedTeam",
            57 => "DeathMatchIndi", 58 => "DeathMatchTeam",
            67 => "SpeedDuo", 68 => "ItemDuo", 70 => "CrossoverIndi",
            _ => ""
        };
        if (room.MiniItemMode) mode = "ItemMiniTeam";
        if (room.MiniAccelMode) mode = "ItemMiniIndi";
        string channel = GameSupport.GetChannelInfo(room.Channel)?.Name;
        bool hasFinishLine = GameModes.RaceDurationMs(room.GameType) == 0;
        DateTime now = DateTime.Now;
        var definitions = GetDefinitions(now);
        var attendanceEvent = MissionAttendance.GetCurrentEvent(now);
        foreach (Player player in members.OfType<Player>())
        {
            bool finished = hasFinishLine && times.TryGetValue(player.ID, out uint time) && GameModes.IsValidFinishTime(time);
            int rank = ranking.TryGetValue(player.ID, out int resultRank) ? resultRank + 1 : int.MaxValue;
            bool won = winnerTeam != 0 ? player.Team == winnerTeam : rank == 1;
            RecordRace(player.UserNo, new Race(track, length, mode, channel, startedPlayerCount, true,
                finished, rank, won && (finished || !hasFinishLine)), definitions, now, player.Session, attendanceEvent);
        }
    }

    internal static void RecordTimeAttack(SessionGroup session, uint trackHash)
    {
        RandomTrack.TrackList.TryGetValue(trackHash, out Track track);
        DateTime now = DateTime.Now;
        RecordRace(session.UserNo, new Race(track, RandomTrack.GetTrackLength(trackHash), "TimeAttack", null,
            1, false, true, int.MaxValue, false), GetDefinitions(now), now, session);
    }

    private static void RecordRace(uint userNo, Race race, Dictionary<uint, Definition> definitions, DateTime now,
        SessionGroup session, MissionAttendance.Event attendanceEvent = null)
    {
        var notices = new List<Definition>();
        lock (ProgressLock)
        {
            string nickname = PlayerIdentity.FindName(userNo);
            try
            {
                string path = GetPath(userNo);
                if (path == null) return;
                PlayerProgress progress = Load(path);
                bool changed = race.Finished && race.Length > 0;
                if (changed)
                {
                    progress.TrackMileage.TryGetValue(race.Track.ID, out long mileage);
                    progress.TrackMileage[race.Track.ID] = Math.Max(0, mileage) + race.Length;
                }
                if (race.Multiplayer && race.Finished)
                    changed |= MissionAttendance.RecordFinish(attendanceEvent, progress.Attendance, nickname, now, race.Length);

                // 前置任务必须在本局之前完成，同一局不会同时推进前后两项。
                var completed = progress.Quests.Where(pair => pair.Value?.CompletionCount > 0)
                    .Select(pair => pair.Key).ToHashSet();
                foreach (Definition definition in definitions.Values)
                {
                    if (progress.Quests.TryGetValue(definition.Id, out QuestState previousState))
                        changed |= IssueReward(progress, definition, previousState);
                    if (definition.Target <= 0 || now < definition.Start || now > definition.End
                        || (definition.Prerequisite != 0 && !completed.Contains(definition.Prerequisite))
                        || !Matches(definition.Restriction, race))
                        continue;

                    int amount = definition.Type switch
                    {
                        1 when race.Multiplayer => 1,
                        2 when race.Finished => 1,
                        3 when race.Finished => race.Length,
                        4 when race.Finished && race.Rank <= definition.Rank => 1,
                        8 when race.Won => 1,
                        _ => 0
                    };
                    if (amount <= 0) continue;
                    if (!progress.Quests.TryGetValue(definition.Id, out QuestState state) || state == null)
                        progress.Quests[definition.Id] = state = new QuestState();
                    DateTime cycle = Cycle(definition, now);
                    int previous = state.Cycle == cycle ? state.Value : 0;
                    if (previous >= definition.Target) continue;

                    state.Cycle = cycle;
                    state.Value = (int)Math.Min(definition.Target, (long)Math.Max(0, previous) + amount);
                    state.UpdatedAt = now;
                    if (state.Value == definition.Target && !definition.OnlyCount)
                    {
                        state.CompletedAt = now;
                        state.CompletionCount++;
                        if (IssueReward(progress, definition, state) && definition.Stocks.Length > 0) notices.Add(definition);
                    }
                    changed = true;
                }
                changed |= IssueFreePassSteps(progress, now);
                if (changed) Save(path, progress);
                PayLucci(userNo, path, progress);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Warn($"[Quest] {nickname} 保存任务进度失败: {ex.Message}");
                return;
            }
        }

        if (session?.Client?.IsAlive != true) return;
        foreach (Definition definition in notices)
        {
            using var packet = new OutPacket("MiniNoticePacket");
            packet.WriteInt(1);
            packet.WriteInt(11);
            packet.WriteInt(0);
            packet.WriteUInt(definition.Id);
            packet.WriteUInt(definition.Stocks[0]);
            packet.WriteInt(0);
            session.Client.Send(packet);
        }
    }

    private static bool Matches(string restriction, Race race)
    {
        if (string.IsNullOrWhiteSpace(restriction)) return true;
        foreach (string key in restriction.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!restrictions.TryGetValue(key, out string conditions)) conditions = key;
            foreach (string condition in conditions.Split('|', StringSplitOptions.TrimEntries))
            {
                if (condition == "solo" && !race.Multiplayer) continue;
                string[] parts = condition.Split(':', 2, StringSplitOptions.TrimEntries);
                if (parts.Length != 2) return false;
                string actual = parts[0] switch
                {
                    "gameType" => race.Mode,
                    "channel" => race.Channel,
                    "track" => race.Track?.ID,
                    "theme" => race.Track?.ID.Split('_')[0],
                    _ => null
                };
                if (parts[0] == "riderCount" && parts[1].Length > 1)
                {
                    int count = Number(parts[1][1..]);
                    bool match = parts[1][0] switch
                    {
                        '+' => race.Riders >= count,
                        '-' => race.Riders <= count,
                        '=' => race.Riders == count,
                        _ => false
                    };
                    if (match) continue;
                }
                if (actual == null || !parts[1].Split(';', StringSplitOptions.TrimEntries)
                    .Contains(actual, StringComparer.OrdinalIgnoreCase))
                    return false;
            }
        }
        return true;
    }

    private static PlayerProgress ReadProgress(uint userNo, bool issueCompetitiveRewards = false)
    {
        lock (ProgressLock)
        {
            string nickname = PlayerIdentity.FindName(userNo);
            try
            {
                string path = GetPath(userNo);
                if (path == null) return new PlayerProgress();
                var progress = Load(path);
                bool changed = false;
                DateTime now = DateTime.Now;
                foreach (Definition definition in GetDefinitions(now, includeEarlierPassSets: true).Values)
                {
                    if (progress.Quests.TryGetValue(definition.Id, out var state))
                        changed |= IssueReward(progress, definition, state);
                }
                changed |= IssueFreePassSteps(progress, now);
                if (progress.DuelLevels.Count > 0)
                {
                    foreach (var period in TimeAttack.GetConfiguredDuelPeriods())
                        changed |= IssueDuelDifficultyRewards(progress, period);
                }
                if (issueCompetitiveRewards)
                {
                    foreach (var reward in CompetitiveRanking.ClosedRewards(userNo, now, progress.CompetitiveRewards))
                    {
                        foreach (uint stock in reward.Stocks) QueueStock(progress, stock);
                        if (reward.Emblem != 0) progress.Emblems.Add(reward.Emblem);
                        progress.CompetitiveRewards.Add(reward.Key);
                        changed = true;
                    }
                }
                if (changed) Save(path, progress);
                PayLucci(userNo, path, progress);
                return progress;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Warn($"[Quest] {nickname} 读取任务进度失败: {ex.Message}");
                return new PlayerProgress();
            }
        }
    }

    private static string GetPath(uint userNo)
    {
        string directory = FileName.Load(userNo)?.NicknameDir;
        return directory == null ? null : Path.Combine(directory, "QuestProgress.json");
    }

    private static void PayLucci(uint userNo, string path, PlayerProgress progress)
    {
        if (progress.LucciRewards.Count == 0) return;
        int pending = progress.LucciRewards.Count;
        foreach (var reward in progress.LucciRewards.ToArray())
        {
            if (!ProfileService.TryPayQuestLucci(userNo, reward.Key, reward.Value)) break;
            progress.LucciRewards.Remove(reward.Key);
        }
        if (progress.LucciRewards.Count != pending) Save(path, progress);
    }

    private static void Save(string path, PlayerProgress progress) =>
        JsonHelper.WriteAllTextAtomic(path, JsonHelper.Serialize(progress), allowCopyFallback: false);

    private static PlayerProgress Load(string path)
    {
        if (path == null) return new PlayerProgress();
        if (!File.Exists(path)) return new PlayerProgress();
        var data = JsonSerializer.Deserialize<PlayerProgress>(JsonHelper.ReadAllTextDetect(path));
        if (data?.Quests == null || data.TrackMileage == null || data.StockRewards == null || data.Emblems == null
            || data.LucciRewards == null || data.PassPoints == null || data.PassRewardSteps == null || data.Attendance == null
            || data.OnlineTime == null || data.DuelLevels == null || data.DuelDifficultyRewardLevels == null
            || data.CompetitiveRewards == null)
            throw new JsonException("任务进度 JSON 无效");
        return data;
    }
}
