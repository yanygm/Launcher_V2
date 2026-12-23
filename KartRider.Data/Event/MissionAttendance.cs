using KartRider.IO.Packet;
using KartRider.Logging;
using Profile;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace KartRider;

internal static class MissionAttendance
{
    internal sealed record Reward(int Number, uint NormalStock, uint UpgradeStock);
    internal sealed record Mission(int Id, int Type, int Goal, string Restriction, DateTime Start, DateTime End);
    internal sealed record Event(int Id, DateTime Start, DateTime End, Reward[] Rewards, Dictionary<int, Mission> Missions)
    {
        internal string Key => $"{Id}:{Start.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}";
        internal Mission GetMission(int number) => Missions.GetValueOrDefault(Id * 100 + number);
    }

    internal sealed class Entry
    {
        public DateTime SignedAt { get; set; }
        public uint Stock { get; set; }
        // null 是旧版单奖励记录；0 是新版已签到但没有额外奖励。
        public uint? BonusStock { get; set; }
        public int Progress { get; set; }
        public DateTime MissionCompletedAt { get; set; }
    }

    private static Event[] events = Array.Empty<Event>();

    internal static void LoadTables(IEnumerable<XDocument> config, IEnumerable<XDocument> quests)
    {
        var missions = new List<Mission>();
        foreach (XElement node in quests.SelectMany(doc => doc.Descendants("QuestItem")))
        {
            int id = Number(node, "id");
            if (id <= 0 || node.Elements("Step").Count() != 1
                || !TryPeriod((string)node.Attribute("eventDateTime"), out DateTime start, out DateTime end))
                continue;
            XElement step = node.Element("Step");
            missions.Add(new Mission(id, Number(step, "type"), Number(step, "achievementCount"),
                (string)step.Attribute("restriction"), start, end));
        }

        var list = new Dictionary<(int, DateTime), Event>();
        foreach (XElement node in config.SelectMany(doc => doc.Descendants("missionAttend")))
        {
            int id = Number(node, "id");
            if (id <= 0 || (string)node.Attribute("eventTarget") != "0"
                || !TryPeriod((string)node.Attribute("openPeriod"), out DateTime start, out DateTime end))
                continue;
            var rewards = node.Elements("reward")
                .Select(r => new Reward(Number(r, "attendCount"), StockId(r, "normalRewardStockId"), StockId(r, "upgradeRewardStockId")))
                .OrderBy(reward => reward.Number).ToArray();
            if (rewards.Length == 0 || rewards.Where((reward, index) => reward.Number != index + 1 || reward.NormalStock == 0).Any())
                continue;
            var eventMissions = missions.Where(mission => mission.Id / 100 == id && mission.Start <= end && mission.End >= start)
                .OrderByDescending(mission => mission.Start == start && mission.End == end)
                .GroupBy(mission => mission.Id).ToDictionary(group => group.Key, group => group.First());
            list.TryAdd((id, start), new Event(id, start, end, rewards, eventMissions));
        }
        events = list.Values.OrderByDescending(e => e.Start).ToArray();
        foreach (Event activity in events)
        {
            Log.Info($"[签到] 数据包保留第 {activity.Id} 期：{activity.Start:yyyy-MM-dd HH:mm} 至 {activity.End:yyyy-MM-dd HH:mm}，{activity.Rewards.Length} 档");
            if (activity.Rewards.Skip(1).Any(reward => reward.UpgradeStock != 0)
                && !activity.Missions.Values.Any(mission => mission.Start <= activity.Start))
                Log.Warn($"[签到] 第 {activity.Id} 期开始时没有有效升级任务，请核对 missionAttendQuest.xml 的 eventDateTime");
        }
    }

    internal static Event GetCurrentEvent(DateTime now) =>
        ProfileService.SettingConfig.EnableMissionAttendance ? events.FirstOrDefault(e => e.Start <= now && now <= e.End) : null;

    internal static byte UserState(DateTime now) => GetCurrentEvent(now) == null ? (byte)0 : (byte)4;

    internal static void WriteDetail(uint userNo, int action, int requested, OutPacket packet, DateTime now)
    {
        Event activity = GetCurrentEvent(now);
        (uint stock, List<Entry> entries) = activity == null ? (0u, new List<Entry>())
            : QuestProgress.UpdateAttendance(userNo, activity.Key, (history, rewards) =>
            {
                RestoreMissingNormalRewards(activity, history, rewards);
                return action == 1 ? Sign(activity, history, rewards, requested, now) : 0u;
            });
        bool canSign = activity != null && entries.Count < activity.Rewards.Length
            && (entries.Count == 0 || entries[^1].SignedAt.Date < now.Date);
        packet.WriteInt(action == 1 ? 1 : 0);
        packet.WriteUInt(stock);
        packet.WriteInt(action == 1 ? (stock == 0 ? 0 : 4) : (canSign ? 4 : 0));
        packet.WriteInt(entries.Count + (canSign && action == 0 ? 1 : 0));
        if (activity == null)
        {
            packet.WriteBytes(new byte[31]); // 无活动时仍保留固定的活动和页尾字段
            return;
        }
        for (int i = 0; i < entries.Count; i++)
            WriteEntry(packet, activity, i + 1, entries[i], claimed: true);
        if (canSign && action == 0)
        {
            int number = entries.Count + 1;
            WriteEntry(packet, activity, number, new Entry
            {
                SignedAt = now,
                Stock = activity.Rewards[number - 1].NormalStock,
                BonusStock = EligibleBonus(activity.Rewards[number - 1], entries.LastOrDefault())
            }, claimed: false);
        }

        packet.WriteInt(activity.Id);
        packet.WriteByte(0); // eventTarget=0：全体玩家
        packet.WriteDateTime(activity.Start);
        packet.WriteDateTime(activity.End);
        packet.WriteInt(0);
        packet.WriteInt(activity.Rewards.Length);
        foreach (Reward reward in activity.Rewards)
        {
            packet.WriteInt(reward.Number);
            packet.WriteUInt(reward.NormalStock);
            packet.WriteUInt(reward.UpgradeStock);
        }
        if (stock > 0)
        {
            // 官服领取应答的页尾为 0 日期 / 0 任务 / 12 / 0，表明领取成功。
            packet.WriteInt(0);
            packet.WriteInt(0);
            packet.WriteByte(12);
            packet.WriteByte(0);
        }
        else
        {
            packet.WriteDateTime(entries.LastOrDefault()?.SignedAt ?? now);
            packet.WriteInt(activity.GetMission(Math.Max(1, entries.Count))?.Id ?? 0);
            packet.WriteByte(4);
            packet.WriteByte(1);
        }
    }

    private static void WriteEntry(OutPacket packet, Event activity, int number, Entry entry, bool claimed)
    {
        Mission mission = activity.GetMission(number);
        packet.WriteInt(activity.Id);
        packet.WriteInt(number);
        packet.WriteDateTime(entry.SignedAt);
        packet.WriteInt(mission?.Id ?? 0);
        packet.WriteInt(mission?.Type ?? 0);
        packet.WriteInt(entry.Progress);
        packet.WriteDateTime(entry.MissionCompletedAt);
        packet.WriteByte(claimed ? (byte)1 : (byte)0);
        packet.WriteUInt(entry.Stock);
        uint bonus = entry.BonusStock.GetValueOrDefault();
        packet.WriteByte(claimed && bonus != 0 ? (byte)1 : (byte)0);
        if (bonus == 0) packet.WriteInt(-1);
        else packet.WriteUInt(bonus);
        packet.WriteByte(4);
    }

    private static uint Sign(Event activity, List<Entry> entries, List<uint> rewards, int requested, DateTime now)
    {
        Entry last = entries.LastOrDefault();
        if (last != null && last.SignedAt.Date >= now.Date)
            return last.SignedAt.Date == now.Date && requested == entries.Count ? last.Stock : 0;
        int next = entries.Count + 1;
        if (next != requested || next > activity.Rewards.Length) return 0;

        Reward reward = activity.Rewards[next - 1];
        uint bonus = EligibleBonus(reward, last);
        if (!CanGrant(reward.NormalStock) || (bonus != 0 && !CanGrant(bonus)))
        {
            Log.Warn($"[签到] 第 {activity.Id} 期第 {next} 档商品不可发放：普通={reward.NormalStock}，额外={bonus}");
            return 0;
        }

        rewards.Add(reward.NormalStock);
        if (bonus != 0) rewards.Add(bonus);
        entries.Add(new Entry { SignedAt = now, Stock = reward.NormalStock, BonusStock = bonus });
        return reward.NormalStock;
    }

    private static void RestoreMissingNormalRewards(Event activity, List<Entry> entries, List<uint> rewards)
    {
        for (int i = 1; i < Math.Min(entries.Count, activity.Rewards.Length); i++)
        {
            Entry entry = entries[i];
            if (entry.BonusStock.HasValue) continue;

            Reward reward = activity.Rewards[i];
            uint bonus = EligibleBonus(reward, entries[i - 1]);
            // 旧版完成任务后只存并发放额外奖励，已入箱或已领取都不再重发。
            if (bonus == 0 || entry.Stock != bonus || !CanGrant(reward.NormalStock)) continue;
            rewards.Add(reward.NormalStock);
            entry.Stock = reward.NormalStock;
            entry.BonusStock = bonus;
        }
    }

    private static uint EligibleBonus(Reward reward, Entry previous) =>
        previous != null && previous.MissionCompletedAt != DateTime.MinValue ? reward.UpgradeStock : 0;

    private static bool CanGrant(uint stock) =>
        Stock.TryGet(stock, out var items) && items != null
        && items.Any(item => !ItemBlacklist.IsBlocked(item.itemCatId, item.itemId));

    internal static bool RecordFinish(Event activity, Dictionary<string, List<Entry>> attendance, string nickname,
        DateTime now, int trackLength)
    {
        if (activity == null || !attendance.TryGetValue(activity.Key, out var history) || history.Count >= activity.Rewards.Length)
            return false;
        Entry entry = history.LastOrDefault();
        if (entry == null || entry.SignedAt.Date != now.Date || entry.MissionCompletedAt != DateTime.MinValue)
            return false;
        Mission mission = activity.GetMission(history.Count);
        if (mission == null || mission.Goal <= 0
            || now < mission.Start || now > mission.End || !Matches(mission.Restriction, nickname))
            return false;

        int amount = mission.Type switch
        {
            3 => 1,
            15 => trackLength, // 赛道 length 和任务目标都以 0.1 km 为单位
            _ => 0
        };
        if (amount <= 0) return false;

        entry.Progress = (int)Math.Min(mission.Goal, (long)Math.Max(0, entry.Progress) + amount);
        if (entry.Progress == mission.Goal)
            entry.MissionCompletedAt = now;
        return true;
    }

    private static bool Matches(string restriction, string nickname)
    {
        if (string.IsNullOrWhiteSpace(restriction)) return true;
        if (restriction != "onSVIP") return false;
        return ProfileService.GetProfileConfig(nickname)?.RiderItem?.Set_HandGearL == 364;
    }

    private static int Number(XElement node, string key) =>
        int.TryParse((string)node.Attribute(key), out int value) ? value : 0;

    private static uint StockId(XElement node, string key) =>
        uint.TryParse((string)node.Attribute(key), out uint value) ? value : 0;

    private static bool TryPeriod(string input, out DateTime start, out DateTime end)
    {
        start = end = DateTime.MinValue;
        string[] dates = input?.Split('~');
        return dates?.Length == 2
            && DateTime.TryParse(dates[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out start)
            && DateTime.TryParse(dates[1], CultureInfo.InvariantCulture, DateTimeStyles.None, out end)
            && end >= start;
    }
}
