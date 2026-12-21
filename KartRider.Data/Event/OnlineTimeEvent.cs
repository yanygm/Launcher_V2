using KartRider.IO.Packet;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace KartRider;

internal static class OnlineTimeEvent
{
    internal sealed record Step(int Id, uint Stock, int Increment, int Target);
    internal sealed record Activity(int Id, DateTime Start, DateTime End, Step[] Steps);

    internal sealed class Progress
    {
        public long OnlineTicks { get; set; }
        public HashSet<int> Claimed { get; set; } = new();
        [JsonIgnore]
        public int Points => (int)(OnlineTicks / TimeSpan.TicksPerMinute) * 15;
    }

    private sealed class Clock
    {
        public DateTime AccountedThrough;
        public DateTime LastPoll;
        public int LastEventId;
        public int LastPoints;
    }

    private const string Title = "累计在线活动";
    private static readonly object OnlineLock = new();
    private static readonly Dictionary<uint, Clock> Clocks = new();

    // 奖励表由服务端下发；客户端只带界面与文案。日期及每档字段来自两份官服初始化回包。
    private static readonly Activity[] Activities =
    {
        Create(261203, 3, 10, (12938,450), (12441,450), (11928,900), (29097,900), (29096,900),
            (32691,900), (32688,900), (32688,1800), (32692,900), (32662,900)),
        Create(261217, 17, 31, (32834,450), (32898,450), (32899,900), (32836,900), (28986,1350),
            (29153,1350), (32836,1350), (29020,1650), (29154,1050), (32877,1050))
    };

    private static Activity Create(int id, int firstDay, int lastDay, params (uint Stock, int Increment)[] rewards)
    {
        int target = 0;
        var steps = rewards.Select((reward, index) =>
            new Step(index + 1, reward.Stock, reward.Increment, target += reward.Increment)).ToArray();
        // 官服包里的日期时间精度为四秒，按已记录的结束时刻，不推迟活动结束。
        return new Activity(id, new DateTime(2026, 12, firstDay, 6, 0, 0),
            new DateTime(2026, 12, lastDay, 5, 59, 56), steps);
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
        DateTime now = DateTime.Now;
        Activity activity = GetActive(now);
        uint stock = 0;
        Progress progress = null;
        if (activity != null && (eventId == 0 || eventId == activity.Id)
            && IsCurrent(session, out uint userNo))
        {
            lock (OnlineLock)
            {
                progress = Collect(userNo, GetClock(userNo, now), activity, now);
                var step = activity.Steps.FirstOrDefault(candidate => candidate.Id == stepId);
                if (progress != null && step != null)
                    progress = QuestProgress.UpdateOnlineTime(userNo, activity, 0, step, out stock);
            }
        }
        using var reply = new OutPacket("PrAddTimeEventReqRewardPacket");
        reply.WriteInt(stock == 0 ? 1 : 0);
        reply.WriteInt(activity?.Id ?? 0);
        reply.WriteInt(stepId);
        reply.WriteUInt(stock);
        session.Client.Send(reply);
        if (activity != null && progress != null) SendStepInfo(session, activity, progress);
    }

    internal static void WriteInit(OutPacket packet, Activity activity, Progress progress, DateTime now)
    {
        packet.WriteInt(activity?.Id ?? 0);
        packet.WriteDateTime(activity?.Start ?? DateTime.MinValue);
        packet.WriteDateTime(activity?.End ?? DateTime.MinValue);
        packet.WriteString(Title);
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
