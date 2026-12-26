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
                // 两种榜单的成功回包首尾均为 01，不回显查询范围。
                outPacket.WriteByte(1);
                outPacket.WriteInt(rows.Length);
                foreach (var player in rows)
                {
                    outPacket.WriteUInt(player.UserNo);
                    outPacket.WriteString(player.Nickname);
                    outPacket.WriteUInt(player.Point);
                    outPacket.WriteInt(player.Rank);
                    outPacket.WriteFloat(player.Percent);
                    outPacket.WriteByte(player.Grade);
                }
                outPacket.WriteByte(1);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
