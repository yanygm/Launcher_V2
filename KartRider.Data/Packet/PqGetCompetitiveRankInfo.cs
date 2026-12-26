using ExcData;
using KartRider;
using KartRider.Common.Network;
using KartRider.Common.Utilities;
using KartRider.IO.Packet;
using KartRider.Logging;
using KartRider_PacketName;
using Profile;
using RiderData;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Windows.Forms.Design;
using System.Xml;
using System.Xml.Linq;

namespace KartRider.Packet
{
    /// <summary>处理 <see cref="PacketName.PqGetCompetitiveRankInfo"/> 数据包。</summary>
    internal sealed class PqGetCompetitiveRankInfo : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqGetCompetitiveRankInfo;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            var now = DateTime.Now;
            var season = CompetitiveRanking.Current(now);
            var player = CompetitiveRanking.Standings(season).Find(row => row.UserNo == session.UserNo);
            // 周榜允许只跑部分赛道，不能用是否进入赛季榜判断周成绩。
            var weeks = season == null ? Array.Empty<int>() : CompetitiveRanking.Records(session.UserNo, season)
                .Select(row => row.Week).Distinct().Where(week => week <= CompetitiveRanking.Week(season, now))
                .OrderBy(week => week).ToArray();
            using (OutPacket outPacket = new OutPacket("PrGetCompetitiveRankInfo"))
            {
                outPacket.WriteByte(1);
                CompetitiveRanking.WriteStanding(outPacket, player);
                outPacket.WriteInt(weeks.Length);
                foreach (int week in weeks)
                {
                    outPacket.WriteByte((byte)week);
                    CompetitiveRanking.WriteStanding(outPacket,
                        CompetitiveRanking.Standings(season, week).Find(row => row.UserNo == session.UserNo));
                }
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
