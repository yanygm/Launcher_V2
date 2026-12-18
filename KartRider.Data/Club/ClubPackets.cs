using System;
using System.Collections.Generic;
using System.Linq;
using KartRider.IO.Packet;
using Profile;

namespace KartRider
{
    internal static class ClubPackets
    {
        internal const int CrewPageSize = 10;

        private static uint GetRP(string nickname) =>
            string.IsNullOrEmpty(nickname) ? 0 : ProfileService.GetProfileConfig(nickname)?.Rider?.RP ?? 0;

        internal static void WriteClubInfo(OutPacket packet, ClubInfo club, bool applied = false)
        {
            string leader = ClubStore.LeaderOf(club);
            ClubMember owner = ClubStore.GetMember(club, leader);
            packet.WriteUInt(club?.Id ?? 0);
            packet.WriteString(club?.Name ?? "");
            packet.WriteDateTime(club?.CreatedAt ?? DateTime.MinValue);
            packet.WriteByte((byte)(club?.Level ?? 0));
            packet.WriteByte(club?.AutoJoin ?? 0);
            packet.WriteUInt(owner?.FixedUserNo ?? 0);
            packet.WriteString(leader);
            packet.WriteInt(club?.Members.Count ?? 0);
            packet.WriteInt(club?.Waiting.Count ?? 0);
            packet.WriteUInt(club?.Bank ?? 0);
            packet.WriteByte((byte)ClubStore.GetRiderCenterLevel(club));
            // 解散预约时间；当前服务端执行立即解散，不保留预约。
            packet.WriteDateTime(DateTime.MinValue);
            packet.WriteString(club?.Intro ?? "");
            packet.WriteInt(club?.Logo ?? 0);
            packet.WriteInt(club?.Line ?? 0);
            packet.WriteUInt(club?.WeeklyActivity ?? 0);
            packet.WriteUInt(club?.Activity ?? 0);
            packet.WriteUInt(club?.MaxActivity ?? 0);
            packet.WriteInt(0);
            packet.WriteInt(club?.MaxMembers ?? 0);
            packet.WriteInt(club == null ? 2 : applied ? 1 : 0);
        }

        internal static void WriteMember(OutPacket packet, ClubInfo club, ClubMember member)
        {
            packet.WriteUInt(member == null ? 0 : club.Id);
            packet.WriteUInt(member?.FixedUserNo ?? 0);
            packet.WriteString(member?.Nickname ?? "");
            packet.WriteUInt(GetRP(member?.Nickname));
            packet.WriteShort((short)(member?.Grade ?? 0));
            // 客户端按「周活跃度、累计活跃度」读取两个连续的 uint32。
            packet.WriteUInt(member?.WeeklyActivity ?? 0);
            packet.WriteUInt(member?.TotalActivity ?? 0);
            packet.WriteDateTime(member?.JoinDate ?? DateTime.MinValue);
            packet.WriteShort(-1);
            packet.WriteShort(0);
            WriteMemberState(packet, member);
            packet.WriteInt(0);
        }

        /// <summary>
        /// 成员列表的「状态」列（新/在线/离线）由后面两个日期决定：
        /// 上次登录时间 &gt; 上次下线时间（或下线时间为空）→ 在线，否则离线；两个日期都为空 → 新。
        /// 官服抓包（Club\俱乐部成员状态.log、俱乐部管理状态.log）已逐条核对：
        /// 刚入会未登录过时两日期为空；登录后写入登录时间；下线后写入下线时间。
        /// </summary>
        private static void WriteMemberState(OutPacket packet, ClubMember member)
        {
            string nickname = member?.Nickname ?? "";
            bool online = ClientManager.GetParent(nickname) != null;
            var (lastLogin, lastLogout) = AdminHistory.GetLastLoginLogout(nickname);
            DateTime login;
            DateTime logout;
            if (online)
            {
                login = lastLogin ?? DateTime.Now;
                // 下线时间必须严格早于本次登录（或为空），客户端才会显示「在线」。
                // WriteDateTime 的时间精度是 4 秒，这里按 4 秒留出间隔避免编码后相等。
                logout = lastLogout.HasValue && lastLogout.Value <= login.AddSeconds(-4)
                    ? lastLogout.Value
                    : DateTime.MinValue;
            }
            else
            {
                DateTime join = member?.JoinDate ?? DateTime.MinValue;
                login = lastLogin ?? (join != DateTime.MinValue ? join : DateTime.Now);
                logout = lastLogout ?? DateTime.MinValue;
                // 离线成员的下线时间必须比登录时间至少晚 4 秒（编码后严格更晚），
                // 否则会被客户端当成「在线」。
                if (logout < login.AddSeconds(4))
                {
                    DateTime now = DateTime.Now;
                    logout = now >= login.AddSeconds(4) ? now : login.AddSeconds(4);
                }
            }
            packet.WriteDateTime(login);
            packet.WriteDateTime(logout);
        }

        internal static void WriteWaitingMember(OutPacket packet, ClubMember member)
        {
            packet.WriteUInt(member.FixedUserNo);
            packet.WriteString(member.Nickname);
            packet.WriteUInt(GetRP(member.Nickname));
        }

        internal static ClubMember[] GetCrewPage(List<ClubMember> members, int page)
        {
            long start = (long)page * CrewPageSize;
            if (members == null || start < 0 || start >= members.Count) return Array.Empty<ClubMember>();
            return members.Skip((int)start).Take(CrewPageSize).ToArray();
        }

        internal static void WriteRecordCounts(OutPacket packet, ClubInfo club)
        {
            packet.WriteUInt(club?.SpeedWins ?? 0);
            packet.WriteUInt(club?.SpeedLosses ?? 0);
            packet.WriteUInt(club?.ItemWins ?? 0);
            packet.WriteUInt(club?.ItemLosses ?? 0);
        }

        internal static void WriteUpgradeConditions(OutPacket packet, ClubInfo club, bool riderCenter)
        {
            int level = riderCenter ? ClubStore.GetRiderCenterLevel(club) : club?.Level ?? 0;
            bool hasNextLevel = level is > 0 and < ClubStore.MaximumLevel;
            int nextLevel = hasNextLevel ? level + 1 : 0;
            var (budget, activity) = ClubStore.GetUpgradeRequirements(nextLevel);

            packet.WriteByte((byte)nextLevel);
            // 客户端按预算（万金币）、活跃度、人数的顺序读取三个整数。
            packet.WriteUInt(budget);
            packet.WriteUInt(activity);
            packet.WriteInt(hasNextLevel ? ClubStore.UpgradeRequiredMembers : 0);
        }

        internal static void WriteDonationHistory(OutPacket packet, ClubInfo club)
        {
            ClubDonation[] history = club?.Donations.Take(10).ToArray() ?? Array.Empty<ClubDonation>();
            ClubDonation last = history.FirstOrDefault();
            packet.WriteString(last == null ? "" : PlayerIdentity.FindName(last.UserNo) ?? last.Nickname);
            packet.WriteInt(history.Length);
            foreach (var entry in history) packet.WriteDateTime(entry.Date);
            packet.WriteInt(history.Length);
            foreach (var entry in history) packet.WriteString(entry.Nickname);
        }
    }
}
