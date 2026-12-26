using KartRider.IO.Packet;
using KartRider_PacketName;
using System;
using System.Linq;

namespace KartRider.Packet
{
    internal sealed class PqGetCompetitivePreRankPacket : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqGetCompetitivePreRankPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            int limit = inPacket.Available >= 8 ? inPacket.ReadInt() : 0;
            int page = inPacket.Available >= 4 ? inPacket.ReadInt() : -1;
            var now = DateTime.Now;
            // 当前赛季占第一页的一个位置，但不出现在历史条目里。
            int reserved = CompetitiveRanking.Current(now) == null ? 0 : 1;
            var rows = limit is > 0 and <= 100 && page >= 0 && page <= int.MaxValue / limit
                ? CompetitiveRanking.HistoricalSeasons(now).Skip(Math.Max(0, page * limit - reserved))
                    .Take(page == 0 ? limit - reserved : limit).ToArray()
                : Array.Empty<CompetitiveRanking.Season>();
            byte status = (byte)(rows.Length == 0 ? 0 : 1);
            using var packet = new OutPacket("PrGetCompetitivePreRankPacket");
            packet.WriteByte(status);
            packet.WriteInt(rows.Length);
            foreach (var season in rows)
            {
                var records = CompetitiveRanking.Records(session.UserNo, season);
                var player = records.Count == 0 ? null
                    : CompetitiveRanking.Standings(season).Find(row => row.UserNo == session.UserNo);
                if (player == null && records.Count > 0)
                {
                    // 部分完成周的成绩不会进入全赛季排名，但历史页面仍需显示。
                    long points = records.Sum(row => (long)row.Point);
                    player = new CompetitiveRanking.Standing(session.UserNo, "", 0,
                        (uint)Math.Min(points, uint.MaxValue), 0, 0);
                }
                packet.WriteByte(byte.Parse(season.Chapter));
                packet.WriteByte(byte.Parse(season.Number));
                packet.WriteByte(player?.Grade ?? 0);
                packet.WriteInt(player?.Rank ?? 0);
                packet.WriteFloat(player?.Percent ?? 0);
            }
            packet.WriteByte(status);
            session.Client.Send(packet);
            return true;
        }
    }

    internal sealed class PqGetCompetitivePreRankCountPacket : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqGetCompetitivePreRankCountPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            using var packet = new OutPacket("PrGetCompetitivePreRankCountPacket");
            packet.WriteInt(CompetitiveRanking.HistoricalSeasons(DateTime.Now).Count());
            packet.WriteByte(1);
            session.Client.Send(packet);
            return true;
        }
    }
}
