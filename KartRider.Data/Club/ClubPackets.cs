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
            packet.WriteUInt(owner?.UserNo ?? 0);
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
            packet.WriteUInt(member?.UserNo ?? 0);
            packet.WriteString(member?.Nickname ?? "");
            packet.WriteUInt(GetRP(member?.Nickname));
            packet.WriteShort((short)(member?.Grade ?? 0));
            // 客户端按「周活跃度、累计活跃度」读取两个连续的 uint32。
            packet.WriteUInt(member?.WeeklyActivity ?? 0);
            packet.WriteUInt(member?.TotalActivity ?? 0);
            packet.WriteDateTime(member?.JoinDate ?? DateTime.MinValue);
            packet.WriteShort(-1);
            packet.WriteShort(0);
            packet.WriteDateTime(member?.GradeChangedAt ?? DateTime.MinValue);
            packet.WriteInt(0);
            packet.WriteInt(0);
        }

        internal static void WriteWaitingMember(OutPacket packet, ClubMember member)
        {
            packet.WriteUInt(member.UserNo);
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
            // 本服升级档位。预算以万金币计，活跃度用原始点数。
            (uint budget, uint activity) = nextLevel switch
            {
                2 => (10u, 100_000u),
                3 => (20u, 200_000u),
                4 => (30u, 300_000u),
                5 => (50u, 500_000u),
                _ => (0u, 0u),
            };

            packet.WriteByte((byte)nextLevel);
            // 客户端按预算（万金币）、活跃度、人数的顺序读取三个整数。
            packet.WriteUInt(budget);
            packet.WriteUInt(activity);
            packet.WriteInt(hasNextLevel ? ClubStore.UpgradeRequiredMembers : 0);
        }

        internal static void WriteDonationHistory(OutPacket packet, ClubInfo club)
        {
            ClubDonation[] history = club?.Donations.Take(10).ToArray() ?? Array.Empty<ClubDonation>();
            packet.WriteString(history.FirstOrDefault()?.Nickname ?? "");
            packet.WriteInt(history.Length);
            foreach (var entry in history) packet.WriteDateTime(entry.Date);
            packet.WriteInt(history.Length);
            foreach (var entry in history) packet.WriteString(entry.Nickname);
        }
    }
}
