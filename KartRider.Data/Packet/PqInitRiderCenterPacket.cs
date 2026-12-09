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
    /// <summary>处理 <see cref="PacketName.PqInitRiderCenterPacket"/> 数据包。</summary>
    internal sealed class PqInitRiderCenterPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqInitRiderCenterPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            int level = ClubStore.GetRiderCenterLevel(ClubStore.GetByNickname(session.Client.Nickname));
            bool hasNextLevel = level is > 0 and < ClubStore.MaximumLevel;
            int nextLevel = hasNextLevel ? level + 1 : 0;
            using (OutPacket outPacket = new OutPacket("PrInitRiderCenterPacket"))
            {
                outPacket.WriteByte((byte)nextLevel);
                outPacket.WriteInt(level == 1 ? 50 : hasNextLevel ? ClubStore.MemberLimitForLevel(nextLevel) : 0);
                outPacket.WriteUInt(level == 1 ? 300000u : hasNextLevel ? ClubStore.ActivityLimitForLevel(nextLevel) : 0);
                outPacket.WriteInt(0);
                outPacket.WriteInt(hasNextLevel ? 0 : 2);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
