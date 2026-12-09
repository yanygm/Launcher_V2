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
    /// <summary>处理 <see cref="PacketName.PqInitClubHQPacket"/> 数据包。</summary>
    internal sealed class PqInitClubHQPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqInitClubHQPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            int level = ClubStore.GetByNickname(session.Client.Nickname)?.Level ?? 0;
            bool hasNextLevel = level is > 0 and < ClubStore.MaximumLevel;
            using (OutPacket outPacket = new OutPacket("PrInitClubHQPacket"))
            {
                outPacket.WriteByte(hasNextLevel ? (byte)(level + 1) : (byte)0);
                outPacket.WriteInt(hasNextLevel ? 50 : 0);
                outPacket.WriteInt(hasNextLevel ? 300000 : 0);
                outPacket.WriteInt(hasNextLevel ? 80 : 0);
                outPacket.WriteInt(ClubStore.MemberLimitForLevel(ClubStore.MaximumLevel));
                outPacket.WriteInt(10);
                outPacket.WriteInt(hasNextLevel ? 0 : 2);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
