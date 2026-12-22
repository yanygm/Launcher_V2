using KartRider.IO.Packet;
using KartRider.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace KartRider;

internal static class OnlineTimeEvent
{
    internal sealed record Step(int Id, uint Stock, int Increment, int Target);
    internal sealed record Activity(int Id, DateTime Start, DateTime End, string Title, Step[] Steps);
    private sealed record Schedule(int Id, DateTime Start, DateTime End, string Title, Reward[] Rewards);
    private sealed record Reward(uint StockId, int Minutes);

    private enum ClaimResult
    {
        PeriodEnded = 0,
        SyncRequired = 1,
        InvalidStock = 4,
        Unavailable = 5,
        Success = 6
    }

    internal sealed class Progress
    {
        public long OnlineTicks { get; set; }
        public HashSet<int> Claimed { get; set; } = new();
        [JsonIgnore]
        public int Points => (int)(OnlineTicks / TimeSpan.TicksPerMinute) * PointsPerMinute;
    }

    private sealed class Clock
    {
        public DateTime AccountedThrough;
        public DateTime LastPoll;
        public int LastEventId;
        public int LastPoints;
    }

    private const string Title = "累计在线活动";
    private const int PointsPerMinute = 15;
    private static readonly object OnlineLock = new();
    private static readonly Dictionary<uint, Clock> Clocks = new();
    private static Activity[] Activities = Array.Empty<Activity>();

    internal static void LoadConfig(string path)
    {
        Activities = Array.Empty<Activity>();
        var schedules = JsonHelper.DeserializeNoBom<Schedule[]>(path);
        if (schedules == null)
        {
            Log.Warn($"[在线活动] {Path.GetFileName(path)} 缺失或无法读取，累计在线活动未启用");
            return;
        }

        var activities = new List<Activity>();
        foreach (var schedule in schedules)
        {
            if (schedule == null || schedule.Id <= 0 || schedule.Start == DateTime.MinValue || schedule.End <= schedule.Start
                || schedule.Rewards is not { Length: > 0 }
                || schedule.Rewards.Any(reward => reward == null || reward.StockId == 0 || reward.Minutes <= 0)
                || schedule.Rewards.Sum(reward => (long)reward.Minutes) > int.MaxValue / PointsPerMinute)
            {
                Log.Warn($"[在线活动] 第 {schedule?.Id} 期的期号、日期或奖励档位无效，已跳过");
                continue;
            }
            if (activities.Any(activity => activity.Id == schedule.Id
                || (activity.Start <= schedule.End && schedule.Start <= activity.End)))
            {
                Log.Warn($"[在线活动] 第 {schedule.Id} 期期号重复或日期与已载入活动重叠，已跳过");
                continue;
            }

            int target = 0;
            var steps = schedule.Rewards.Select((reward, index) =>
            {
                int increment = reward.Minutes * PointsPerMinute;
                target += increment;
                return new Step(index + 1, reward.StockId, increment, target);
            }).ToArray();
            activities.Add(new Activity(schedule.Id, schedule.Start, schedule.End,
                string.IsNullOrWhiteSpace(schedule.Title) ? Title : schedule.Title, steps));
            Log.Info($"[在线活动] 第 {schedule.Id} 期：{schedule.Start:yyyy-MM-dd HH:mm:ss} 至 {schedule.End:yyyy-MM-dd HH:mm:ss}，{steps.Length} 档");
        }
        Activities = activities.OrderBy(activity => activity.Start).ToArray();
    }

    internal static Activity GetActive(DateTime now) =>
        Activities.FirstOrDefault(activity => activity.Start <= now && now <= activity.End);

    private static Clock GetClock(uint userNo, DateTime now)
    {
        if (!Clocks.TryGetValue(userNo, out var clock))
            Clocks[userNo] = clock = new Clock { AccountedThrough = now, LastPoll = now };
        return clock;
    }

    private static Progress Collect(uint userNo, Clock clock, Activity active, DateTime now)
    {
        Progress current = null;
        foreach (Activity activity in Activities)
        {
            DateTime from = clock.AccountedThrough > activity.Start ? clock.AccountedThrough : activity.Start;
            DateTime to = now < activity.End ? now : activity.End;
            long elapsed = Math.Max(0, (to - from).Ticks);
            if (elapsed == 0 && activity != active) continue;

            var progress = QuestProgress.UpdateOnlineTime(userNo, activity, elapsed);
            if (progress == null) return null;
            if (elapsed > 0) clock.AccountedThrough = to;
            if (activity == active) current = progress;
        }
        if (now > clock.AccountedThrough) clock.AccountedThrough = now;
        return current;
    }

    private static bool IsCurrent(SessionGroup session, out uint userNo)
    {
        userNo = session?.UserNo ?? 0;
        return session?.Client?.IsAlive == true && userNo != 0
            && ReferenceEquals(ClientManager.GetParent(userNo), session);
    }

    internal static void Init(SessionGroup session)
    {
        DateTime now = DateTime.Now;
        Activity activity = GetActive(now);
        Progress progress = null;
        if (activity != null && IsCurrent(session, out uint userNo))
        {
            lock (OnlineLock)
            {
                var clock = GetClock(userNo, now);
                progress = Collect(userNo, clock, activity, now);
                if (progress != null)
                {
                    clock.LastEventId = activity.Id;
                    clock.LastPoints = progress.Points;
                }
            }
        }
        using var packet = new OutPacket("PrAddTimeEventInitPacket");
        WriteInit(packet, activity, progress ?? new Progress(), now);
        session.Client.Send(packet);
    }

    internal static void Tick(SessionGroup session, bool requested = false)
    {
        if (!IsCurrent(session, out uint userNo)) return;
        DateTime now = DateTime.Now;
        Activity activity = GetActive(now);
        lock (OnlineLock)
        {
            if (activity == null)
            {
                RemoveClock(userNo, now);
                return;
            }
            var clock = GetClock(userNo, now);
            if (!requested && now - clock.LastPoll < TimeSpan.FromMinutes(1)) return;
            clock.LastPoll = now;
            var progress = Collect(userNo, clock, activity, now);
            if (progress == null) return;
            int previous = clock.LastEventId == activity.Id ? clock.LastPoints : 0;
            clock.LastEventId = activity.Id;
            clock.LastPoints = progress.Points;
            int reached = activity.Steps.LastOrDefault(step => step.Target > previous && step.Target <= progress.Points)?.Id ?? 0;
            if (reached != 0)
                SendStepInfo(session, activity, progress, reached);
            else if (requested || previous != progress.Points)
            {
                using var packet = new OutPacket("PrAddTimeEventInfoPacket");
                packet.WriteInt(activity.Id);
                packet.WriteInt(progress.Points);
                session.Client.Send(packet);
            }
        }
    }

    internal static void EndSession(uint userNo, DateTime now)
    {
        lock (OnlineLock)
        {
            // 切频道时，新会话可能已接管昵称；只有最后一条连接退出才结清本段在线时间。
            if (ClientManager.GetParent(userNo) == null) RemoveClock(userNo, now);
        }
    }

    private static void RemoveClock(uint userNo, DateTime now)
    {
        if (!Clocks.TryGetValue(userNo, out var clock)) return;
        Collect(userNo, clock, null, now);
        Clocks.Remove(userNo);
    }

    internal static void CheckStep(SessionGroup session)
    {
        DateTime now = DateTime.Now;
        Activity activity = GetActive(now);
        if (activity == null || !IsCurrent(session, out uint userNo)) return;
        lock (OnlineLock)
        {
            var progress = Collect(userNo, GetClock(userNo, now), activity, now);
            if (progress != null) SendStepInfo(session, activity, progress);
        }
    }

    internal static void Claim(SessionGroup session, int eventId, int stepId)
    {
        if (!IsCurrent(session, out uint userNo)) return;
        lock (OnlineLock)
        {
            DateTime now = DateTime.Now;
            Activity activity = GetActive(now);
            if (activity == null || (eventId != 0 && eventId != activity.Id))
            {
                SendClaimReply(session, ClaimResult.PeriodEnded, null, null, stepId, 0, now);
                return;
            }

            var step = activity.Steps.FirstOrDefault(candidate => candidate.Id == stepId);
            var progress = Collect(userNo, GetClock(userNo, now), activity, now);
            ClaimResult result = ClaimStep(userNo, activity, step, ref progress, out uint stock);
            SendClaimReply(session, result, activity, progress, stepId, stock, now);
        }
    }

    private static ClaimResult ClaimStep(uint userNo, Activity activity, Step step, ref Progress progress, out uint stock)
    {
        stock = 0;
        if (progress == null) return ClaimResult.Unavailable;
        if (step == null || progress.Points < step.Target) return ClaimResult.SyncRequired;

        progress = QuestProgress.UpdateOnlineTime(userNo, activity, 0, step, out stock);
        if (progress == null) return ClaimResult.Unavailable;
        return stock != 0 ? ClaimResult.Success : ClaimResult.InvalidStock;
    }

    private static void SendClaimReply(SessionGroup session, ClaimResult result, Activity activity, Progress progress,
        int stepId, uint stock, DateTime now)
    {
        using var reply = new OutPacket("PrAddTimeEventReqRewardPacket");
        WriteClaimReply(reply, result, activity, progress, stepId, stock, now);
        session.Client.Send(reply);
    }

    private static void WriteClaimReply(OutPacket reply, ClaimResult result, Activity activity, Progress progress,
        int stepId, uint stock, DateTime now)
    {
        // 客户端按「状态、完整进度、档位、商品、时间」读取；0 是活动已结束，6 是领取成功。
        reply.WriteInt((int)result);
        WriteProgress(reply, activity, progress ?? new Progress());
        reply.WriteInt(stepId);
        reply.WriteUInt(stock);
        reply.WriteDateTime(now);
    }

    internal static void WriteInit(OutPacket packet, Activity activity, Progress progress, DateTime now)
    {
        packet.WriteInt(activity?.Id ?? 0);
        packet.WriteDateTime(activity?.Start ?? DateTime.MinValue);
        packet.WriteDateTime(activity?.End ?? DateTime.MinValue);
        packet.WriteString(activity?.Title ?? Title);
        packet.WriteInt(activity?.Steps.Length ?? 0);
        if (activity != null)
        {
            foreach (Step step in activity.Steps)
            {
                packet.WriteInt(step.Id);
                packet.WriteInt(step.Id);
                packet.WriteInt(1);
                packet.WriteUInt(step.Stock);
                packet.WriteInt(step.Increment);
                packet.WriteInt(step.Target);
            }
        }
        packet.WriteInt(0);
        WriteProgress(packet, activity, progress);
        packet.WriteDateTime(now);
        packet.WriteInt(0);
    }

    private static void SendStepInfo(SessionGroup session, Activity activity, Progress progress, int reached = 0)
    {
        using var packet = new OutPacket("PrAddTimeEventStepInfoPacket");
        WriteProgress(packet, activity, progress);
        packet.WriteInt(reached);
        session.Client.Send(packet);
    }

    private static void WriteProgress(OutPacket packet, Activity activity, Progress progress)
    {
        packet.WriteInt(activity?.Id ?? 0);
        packet.WriteInt(progress.Points);
        packet.WriteInt(0);
        packet.WriteInt(activity?.Steps.Length ?? 0);
        if (activity == null) return;
        foreach (Step step in activity.Steps)
        {
            packet.WriteInt(step.Id);
            packet.WriteByte(progress.Claimed.Contains(step.Id) ? (byte)1 : (byte)0);
            packet.WriteByte(progress.Points >= step.Target ? (byte)1 : (byte)0);
        }
    }
}
