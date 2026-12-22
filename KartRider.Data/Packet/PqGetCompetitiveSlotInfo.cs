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
    /// <summary>处理 <see cref="PacketName.PqGetCompetitiveSlotInfo"/> 数据包。</summary>
    internal sealed class PqGetCompetitiveSlotInfo : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqGetCompetitiveSlotInfo;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            var now = DateTime.Now;
            var season = CompetitiveRanking.Current(now);
            CompetitiveRanking.SendSlots(session, season, season == null ? 0 : CompetitiveRanking.Week(season, now));
            return true;
        }
    }
}
