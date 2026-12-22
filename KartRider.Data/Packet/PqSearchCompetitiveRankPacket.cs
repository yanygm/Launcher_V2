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
    /// <summary>处理 <see cref="PacketName.PqSearchCompetitiveRankPacket"/> 数据包。</summary>
    internal sealed class PqSearchCompetitiveRankPacket : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqSearchCompetitiveRankPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            int limit = inPacket.Available >= 9 ? Math.Clamp(inPacket.ReadInt(), 1, 100) : 10;
            int page = inPacket.Available >= 5 ? Math.Clamp(inPacket.ReadInt(), 0, CompetitiveRanking.VisibleRanks) : 0;
            byte scope = inPacket.Available >= 1 ? inPacket.ReadByte() : (byte)0;
            string nickname = inPacket.Available >= 4 ? inPacket.ReadString().Trim() : "";
            var rows = CompetitiveRanking.VisibleStandings(DateTime.Now, scope)
                .Where(player => player.Nickname.Contains(nickname, StringComparison.OrdinalIgnoreCase))
                .Skip(page * limit).Take(limit).ToArray();
            using (OutPacket outPacket = new OutPacket("PrSearchCompetitiveRankPacket"))
            {
                outPacket.WriteByte(scope);
                outPacket.WriteInt(rows.Length);
                foreach (var player in rows)
                {
                    outPacket.WriteString(player.Nickname);
                    outPacket.WriteUInt(player.Point);
                    outPacket.WriteInt(player.Rank);
                    outPacket.WriteUInt(player.UserNo);
                    outPacket.WriteByte(player.Grade);
                }
                outPacket.WriteByte(scope);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
