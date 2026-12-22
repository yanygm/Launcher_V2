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
    /// <summary>处理 <see cref="PacketName.PqGetCompetitiveCount"/> 数据包。</summary>
    internal sealed class PqGetCompetitiveCount : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqGetCompetitiveCount;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            var now = DateTime.Now;
            var season = CompetitiveRanking.Current(now);
            using (OutPacket outPacket = new OutPacket("PrGetCompetitiveCount"))
            {
                if (season != null && season.Tracks.TryGetValue(CompetitiveRanking.Week(season, now), out var tracks))
                {
                    var records = CompetitiveRanking.Records(session.UserNo, season, CompetitiveRanking.Week(season, now));
                    foreach (uint track in tracks)
                    {
                        var best = records.Find(row => row.Track == track);
                        outPacket.WriteUInt(track);
                        outPacket.WriteShort(best?.FinishDate == now.Date
                            ? (short)Math.Clamp(best.DailyFinishes, 0, short.MaxValue) : (short)0);
                    }
                }
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
