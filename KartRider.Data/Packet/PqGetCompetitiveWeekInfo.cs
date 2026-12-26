using KartRider.IO.Packet;
using KartRider_PacketName;
using System;
using System.Linq;

namespace KartRider.Packet
{
    internal sealed class PqGetCompetitiveWeekInfo : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqGetCompetitiveWeekInfo;

        protected override bool Handle(SessionGroup session, InPacket inPacket) =>
            CompetitiveDetails.Send(session, inPacket, false);
    }

    internal sealed class PqGetCompetitiveSeasonInfo : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqGetCompetitiveSeasonInfo;

        protected override bool Handle(SessionGroup session, InPacket inPacket) =>
            CompetitiveDetails.Send(session, inPacket, true);
    }

    internal static class CompetitiveDetails
    {
        internal static bool Send(SessionGroup session, InPacket request, bool seasonView)
        {
            var now = DateTime.Now;
            var season = CompetitiveRanking.Current(now);
            int current = season == null ? 0 : CompetitiveRanking.Week(season, now);
            uint userNo = request.Available >= 4 ? request.ReadUInt() : 0;
            var target = userNo == 0 ? null : CompetitiveRanking.Standings(season, seasonView ? 0 : current)
                .Find(row => row.UserNo == userNo);
            using var packet = new OutPacket(seasonView ? "PrGetCompetitiveSeasonInfo" : "PrGetCompetitiveWeekInfo");
            if (seasonView)
            {
                // 赛季详情在总排名前有独立前缀，日志第 198 行为 47；周详情直接以周数开始。
                packet.WriteByte(target == null ? (byte)0 : (byte)0x47);
                CompetitiveRanking.WriteStanding(packet, target);
            }
            if (target == null)
            {
                packet.WriteInt(0);
            }
            else
            {
                var weeks = CompetitiveRanking.Records(userNo, season, seasonView ? 0 : current)
                    .Where(row => row.Week <= current && row.Week <= byte.MaxValue)
                    .GroupBy(row => row.Week).OrderBy(group => group.Key).ToArray();
                packet.WriteInt(weeks.Length);
                foreach (var group in weeks)
                {
                    packet.WriteByte((byte)group.Key);
                    var standing = seasonView ? CompetitiveRanking.Standings(season, group.Key)
                        .Find(row => row.UserNo == userNo) : target;
                    CompetitiveRanking.WriteStanding(packet, standing);
                    CompetitiveRanking.WriteSlots(packet, group.ToList());
                }
            }
            session.Client.Send(packet);
            return true;
        }
    }
}
