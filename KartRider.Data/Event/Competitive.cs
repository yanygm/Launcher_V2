using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using KartRider;
using KartRider.Common.Utilities;
using Profile;
using KartRider.Logging;
using KartRider.IO.Packet;

namespace KartRider
{
    public class CompetitiveData
    {
        public string Season { get; set; }
        public int Week { get; set; }
        public DateTime FinishDate { get; set; }
        public DateTime BestAt { get; set; }
        public int DailyFinishes { get; set; }
        public uint Track { get; set; }
        public ushort Kart { get; set; }
        public uint Time { get; set; }
        public short Booster { get; set; }
        public uint BoosterPoint { get; set; }
        public short Crash { get; set; }
        public uint CrashPoint { get; set; }
        public uint Point { get; set; }
    }

    internal static class CompetitiveRanking
    {
        private static readonly object Gate = new();

        internal const int VisibleRanks = 100;
        internal sealed record Season(string Key, string Chapter, string Number, DateTime Start, DateTime End,
            byte Speed, uint JoinBonus, Dictionary<int, uint[]> Tracks);
        internal sealed record Attempt(string Season, int Week, uint Track, byte Speed, byte GameType, ushort Kart)
        {
            public uint Time { get; set; }
            public (short Booster, short Crash)? DrivingStats { get; set; }
        }
        internal sealed record Standing(uint UserNo, string Nickname, int Rank, uint Point, byte Grade, float Percent);
        internal sealed record Reward(string Key, uint[] Stocks, ushort Emblem);

        private static IEnumerable<Season> Seasons()
        {
            var root = TimeAttack.timeAttackCompetitive.Root;
            if (!byte.TryParse((string)root?.Attribute("gameSpeed"), out byte speed)) yield break;
            foreach (var node in root.Elements("Competitive"))
            {
                string[] dates = ((string)node.Attribute("openPeriod"))?.Split('~', StringSplitOptions.TrimEntries);
                const string format = "yyyy-M-d'T'HH:mm:ss";
                if (dates?.Length != 2
                    || !DateTime.TryParseExact(dates[0], format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
                    || !DateTime.TryParseExact(dates[1], format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
                    || end < start)
                    continue;
                var tracks = new Dictionary<int, uint[]>();
                foreach (var set in node.Descendants("Set"))
                {
                    if (!int.TryParse((string)set.Attribute("setId"), out int week) || week <= 0) continue;
                    tracks.TryAdd(week, set.Elements("slot").Select(slot => (string)slot.Attribute("trackId"))
                        .Where(id => !string.IsNullOrWhiteSpace(id))
                        .Select(id => Adler32Helper.GenerateAdler32_UNICODE(id, 0)).Distinct().ToArray());
                }
                string chapter = (string)node.Attribute("chapterId");
                string number = (string)node.Attribute("seasonId");
                string key = FormattableString.Invariant($"{chapter}:{number}:{start:yyyyMMddHHmmss}:{end:yyyyMMddHHmmss}");
                uint.TryParse((string)node.Attribute("joinBonus"), out uint joinBonus);
                yield return new Season(key, chapter, number, start, end, speed, joinBonus, tracks);
            }
        }

        internal static Season Current(DateTime now) => Seasons()
            .FirstOrDefault(season => now >= season.Start && now - season.End < TimeSpan.FromSeconds(1));

        internal static int Week(Season season, DateTime now) =>
            1 + (int)(now - season.Start).TotalDays / 7;

        internal static Attempt Start(DateTime now, uint track, byte speed, byte gameType, ushort kart)
        {
            var season = Current(now);
            if (season == null || season.Speed != speed || gameType != 0) return null;
            int week = Week(season, now);
            return season.Tracks.TryGetValue(week, out var tracks) && tracks.Contains(track)
                ? new Attempt(season.Key, week, track, speed, gameType, kart) : null;
        }

        private static List<CompetitiveData> Load(string path) => File.Exists(path)
            ? JsonHelper.DeserializeNoBom<List<CompetitiveData>>(path) : new List<CompetitiveData>();

        internal static void Submit(SessionGroup session)
        {
            if (session.CompetitiveAttempt is not { Time: > 0, DrivingStats: { } stats } attempt) return;
            Season season;
            lock (Gate)
            {
                var now = DateTime.Now;
                season = Current(now);
                if (season?.Key != attempt.Season || Week(season, now) != attempt.Week)
                {
                    session.CompetitiveAttempt = null;
                    return;
                }
                if (!Record(session.UserNo, attempt, attempt.Time, stats.Booster, stats.Crash)) return;
                session.CompetitiveAttempt = null;
            }
            SendSlots(session, season, attempt.Week);
        }

        private static bool Record(uint userNo, Attempt attempt, uint time, short booster, short crash)
        {
            if (!GameModes.IsValidFinishTime(time) || booster < 0 || crash < 0) return false;
            var score = new CompleteTrackScoreCalculator().CalculateTrackScoreDetails(
                attempt.Track, time, booster, crash, TimeAttack.GetTrackDictionary());
            if (score == null) return false;

            try
            {
                string path = FileName.Load(userNo)?.Competitive_LoadFile;
                if (path == null) return false;
                var records = Load(path);
                if (records == null) return false; // 保留无法读取的原档
                int index = records.FindIndex(row => row?.Season == attempt.Season
                    && row.Week == attempt.Week && row.Track == attempt.Track);
                var old = index < 0 ? null : records[index];
                var best = old != null && (old.Point > score.TotalScore
                    || (old.Point == score.TotalScore && old.Time <= time)) ? old : new CompetitiveData
                {
                    Season = attempt.Season, Week = attempt.Week, Track = attempt.Track, Kart = attempt.Kart,
                    Time = time, BestAt = DateTime.Now, Booster = booster, BoosterPoint = score.BoostScore, Crash = crash,
                    CrashPoint = score.CrashScore, Point = score.TotalScore
                };
                var today = DateTime.Today;
                best.DailyFinishes = old?.FinishDate == today ? Math.Min(old.DailyFinishes, int.MaxValue - 1) + 1 : 1;
                best.FinishDate = today;
                if (index < 0) records.Add(best);
                else records[index] = best;
                JsonHelper.WriteAllTextAtomic(path, JsonHelper.Serialize(records), allowCopyFallback: false);
                Log.Info($"[竞争排位] {userNo} {attempt.Season} 第 {attempt.Week} 周 {attempt.Track:X8}：{time} ms，{score.TotalScore} 分");
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Warn($"[竞争排位] {userNo} 保存成绩失败：{ex.Message}");
                return false;
            }
        }

        internal static List<CompetitiveData> Records(uint userNo, Season season, int week = 0)
        {
            if (season == null) return new();
            try
            {
                string path = FileName.Load(userNo)?.Competitive_LoadFile;
                if (path != null && Load(path) is { } records)
                    return records.Where(row => row?.Season == season.Key && (week == 0 || row.Week == week)
                        && season.Tracks.TryGetValue(row.Week, out var tracks) && tracks.Contains(row.Track)
                        && GameModes.IsValidFinishTime(row.Time)).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Warn($"[竞争排位] {userNo} 读取成绩失败：{ex.Message}");
            }
            return new();
        }

        internal static List<Standing> Standings(Season season, int week = 0)
        {
            if (season == null) return new();
            var players = PlayerIdentity.GetPlayers();
            lock (Gate)
            {
                var ranked = players.Select(player => (UserNo: player.Key, Nickname: player.Value,
                        Weeks: Records(player.Key, season, week).GroupBy(row => row.Week)
                            .Select(rows => (Rows: rows, Complete: season.Tracks[rows.Key].All(track => rows.Any(row => row.Track == track))))
                            .Where(entry => week != 0 || entry.Complete).ToArray()))
                    .Where(player => player.Weeks.Length > 0)
                    .Select(player => (player.UserNo, player.Nickname,
                        Points: player.Weeks.Sum(entry => entry.Rows.Sum(row => (long)row.Point) + (entry.Complete ? season.JoinBonus : 0)),
                        Time: player.Weeks.Sum(entry => entry.Rows.Sum(row => (long)row.Time))))
                    .OrderByDescending(player => player.Points).ThenBy(player => player.Time)
                    .ThenBy(player => player.UserNo).ToList();
                var grades = TimeAttack.timeAttackCompetitiveData.Descendants("grade")
                    .Select(row => (Rank: (int?)row.Attribute("rank"), Percent: (int?)row.Attribute("percent"),
                        Grade: (int?)row.Attribute("grade"))).ToArray();
                // 同分共享名次和段位；时间与用户编号只决定同分组内的显示顺序。
                int rank = 0;
                return ranked.Select((player, index) =>
                {
                    if (index == 0 || ranked[index - 1].Points != player.Points)
                        rank = index + 1;
                    int grade = grades.FirstOrDefault(row => row.Rank >= rank
                        || (row.Percent is int limit && rank * 10000L <= limit * (long)ranked.Count)).Grade ?? byte.MaxValue;
                    return new Standing(player.UserNo, player.Nickname, rank, (uint)Math.Min(player.Points, uint.MaxValue),
                        (byte)grade, (rank * 10000L / ranked.Count) / 100f);
                }).ToList();
            }
        }

        internal static List<Standing> VisibleStandings(DateTime now, byte scope) =>
            Current(now) is { } season
                ? Standings(season, scope == 0 ? Week(season, now) : 0).Take(VisibleRanks).ToList()
                : new();

        internal static IEnumerable<Season> HistoricalSeasons(DateTime now) => Seasons()
            .Where(s => now - s.End >= TimeSpan.FromSeconds(1) && byte.TryParse(s.Chapter, out _)
                && byte.TryParse(s.Number, out _))
            .OrderByDescending(s => s.Start).DistinctBy(s => (s.Chapter, s.Number));

        internal static void WriteStanding(OutPacket packet, Standing player)
        {
            packet.WriteUInt(player?.Point ?? 0);
            packet.WriteByte(player?.Grade ?? byte.MaxValue);
            packet.WriteInt(player?.Rank ?? 0);
            packet.WriteFloat(player?.Percent ?? 0);
        }

        internal static IEnumerable<Reward> ClosedRewards(uint userNo, DateTime now, HashSet<string> issued)
        {
            foreach (var season in Seasons().Where(season => season.Start < now))
            {
                var rewardSet = TimeAttack.timeAttackCompetitiveReward.Descendants("RewardListSet")
                    .FirstOrDefault(row => (string)row.Attribute("chapterId") == season.Chapter
                        && (string)row.Attribute("seasonId") == season.Number);
                if (rewardSet == null) continue;
                List<CompetitiveData> records;
                lock (Gate) records = Records(userNo, season);
                if (records.Count == 0) continue;
                foreach (var list in rewardSet.Elements("RewardList"))
                {
                    string name = (string)list.Attribute("name");
                    string key = $"{season.Key}:{name}";
                    if (issued.Contains(key)) continue;
                    int week = 0;
                    DateTime ends = season.End.AddSeconds(1);
                    if (name != "season")
                    {
                        if (name == null || !name.StartsWith("week", StringComparison.Ordinal)
                            || !int.TryParse(name.AsSpan(4), out week) || !season.Tracks.ContainsKey(week)
                            || !records.Any(row => row.Week == week))
                            continue;
                        ends = season.Start.AddDays(Math.Min(7.0 * week, (ends - season.Start).TotalDays));
                    }
                    if (now < ends || now - ends >= TimeSpan.FromDays(7)) continue;
                    var player = Standings(season, week).Find(row => row.UserNo == userNo);
                    if (player == null) continue;
                    var reward = list.Elements("reward").FirstOrDefault(row => (int?)row.Attribute("grade") == player.Grade);
                    if (reward == null) continue;
                    uint[] stocks = ((string)reward.Attribute("stockId") ?? "").Split(',')
                        .Select(id => uint.TryParse(id, out uint stock) ? stock : 0).Where(stock => stock > 0).ToArray();
                    ushort.TryParse((string)reward.Attribute("emblemId"), out ushort emblem);
                    if (stocks.Length > 0 || emblem != 0)
                        yield return new Reward(key, stocks, emblem);
                }
            }
        }

        internal static void SendSlots(SessionGroup session, Season season, int week)
        {
            var records = Records(session.UserNo, season, week);
            using var packet = new OutPacket("PrGetCompetitiveSlotInfo");
            WriteSlots(packet, records);
            session.Client.Send(packet);
        }

        internal static void WriteSlots(OutPacket packet, List<CompetitiveData> records)
        {
            packet.WriteInt(records.Count);
            foreach (var row in records.OrderBy(record => record.Track))
            {
                packet.WriteUInt(row.Track);
                packet.WriteUInt(row.Track);
                packet.WriteUShort(row.Kart);
                packet.WriteUInt(row.Time);
                // 时间分相对基准分的有符号差值，不含驾驶奖励。
                packet.WriteInt((int)((long)row.Point - row.BoosterPoint - row.CrashPoint - 10000));
                packet.WriteShort(row.Booster);
                packet.WriteUInt(row.BoosterPoint);
                packet.WriteShort(row.Crash);
                packet.WriteUInt(row.CrashPoint);
                packet.WriteUInt(row.Point);
                if (row.BestAt == default) packet.WriteInt(0);
                else packet.WriteDateTime(row.BestAt);
            }
        }
    }

    public class CompleteTrackScoreCalculator
    {
        /// <summary>
        /// 从XML文件加载赛道数据
        /// </summary>
        public Dictionary<uint, TrackData> LoadFromXml(XDocument doc)
        {
            Dictionary<uint, TrackData> TrackDictionary = new Dictionary<uint, TrackData>();

            foreach (XElement trackElement in doc.Descendants("TrackInfo"))
            {
                uint trackId = Adler32Helper.GenerateAdler32_UNICODE(trackElement.Attribute("trackId").Value, 0);
                uint standardTime = uint.Parse(trackElement.Attribute("time").Value);

                TrackData trackData = new TrackData
                {
                    TrackId = trackId,
                    StandardTime = standardTime
                };

                foreach (XElement bonusElement in trackElement.Elements("driveBonus"))
                {
                    string type = bonusElement.Attribute("type").Value;
                    uint count = uint.Parse(bonusElement.Attribute("count").Value);
                    uint point = uint.Parse(bonusElement.Attribute("point").Value);

                    trackData.Bonuses.Add(new DriveBonus
                    {
                        Type = type,
                        Count = count,
                        Point = point
                    });
                }

                TrackDictionary[trackId] = trackData;
            }
            return TrackDictionary;
        }

        /// <summary>
        /// 计算指定赛道的详细得分（碰撞得分只取最高优先级）
        /// </summary>
        public TrackScoreDetails CalculateTrackScoreDetails(
            uint trackId,
            uint actualTime,
            short actualBoostCount,
            short actualCrashCount,
            Dictionary<uint, TrackData> TrackDictionary)
        {
            if (!TrackDictionary.ContainsKey(trackId))
            {
                Log.Info($"找不到赛道ID: {trackId}");
                return null;
            }

            TrackData track = TrackDictionary[trackId];
            uint timeScore = CalculateTimeScore(track.StandardTime, actualTime);
            uint boostScore = CalculateBoostScore(track.Bonuses, actualBoostCount);
            uint crashScore = CalculateCrashScoreWithPriority(track.Bonuses, actualCrashCount);

            return new TrackScoreDetails
            {
                TrackId = trackId,
                TotalScore = timeScore + boostScore + crashScore,
                TimeScore = timeScore,
                BoostScore = boostScore,
                CrashScore = crashScore,
            };
        }

        /// <summary>
        /// 计算加速得分（累加所有符合条件的分数）
        /// </summary>
        private uint CalculateBoostScore(List<DriveBonus> bonuses, short actualBoostCount)
        {
            uint score = 0;
            foreach (var bonus in bonuses.Where(b => b.Type == "boooster"))
            {
                if (actualBoostCount > bonus.Count)
                {
                    score += bonus.Point;
                }
            }
            return score;
        }

        /// <summary>
        /// 计算碰撞得分（只取最高优先级的符合条件分数）
        /// 优先级：count值越小，优先级越高（条件越严格）
        /// </summary>
        private uint CalculateCrashScoreWithPriority(List<DriveBonus> bonuses, short actualCrashCount)
        {
            // 获取所有crash类型的奖励，并按count升序排序（优先级从高到低）
            var crashBonuses = bonuses
                .Where(b => b.Type == "crash")
                .OrderBy(b => b.Count)
                .ToList();

            // 依次检查，返回第一个符合条件的分数（最高优先级）
            foreach (var bonus in crashBonuses)
            {
                if (actualCrashCount < bonus.Count)
                {
                    return bonus.Point;
                }
            }

            // 没有符合条件的情况
            return 0;
        }

        /// <summary>
        /// 根据标准时间和实际用时计算时间成绩得分
        /// </summary>
        /// <param name="standardTime">标准时间</param>
        /// <param name="actualTime">实际用时</param>
        /// <returns>时间成绩得分</returns>
        private uint CalculateTimeScore(uint standardTime, uint actualTime)
        {
            long deviation = (long)actualTime - standardTime;
            return (uint)Math.Max(0, 10000 - deviation * (deviation < 0 ? 0.5 : 0.2));
        }
    }

    // 赛道得分明细类（包含时间成绩）
    public class TrackScoreDetails
    {
        public uint TrackId { get; set; }
        public uint TotalScore { get; set; }      // 总得分
        public uint TimeScore { get; set; }       // 时间成绩得分
        public uint BoostScore { get; set; }      // 加速得分
        public uint CrashScore { get; set; }      // 碰撞得分
    }

    // 赛道数据类
    public class TrackData
    {
        public uint TrackId { get; set; }
        public uint StandardTime { get; set; }
        public List<DriveBonus> Bonuses { get; set; }

        public TrackData()
        {
            Bonuses = new List<DriveBonus>();
        }
    }

    // 奖励信息类
    public class DriveBonus
    {
        public string Type { get; set; }
        public uint Count { get; set; }
        public uint Point { get; set; }
    }
}
