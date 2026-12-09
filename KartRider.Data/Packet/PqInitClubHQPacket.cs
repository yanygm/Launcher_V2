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
    internal sealed class PqInitClubHQPacket : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqInitClubHQPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            using (OutPacket outPacket = new OutPacket("PrInitClubHQPacket"))
            {
                outPacket.WriteByte(2);
                outPacket.WriteInt(50);
                outPacket.WriteInt(300000);
                outPacket.WriteInt(80);
                outPacket.WriteInt(500);
                outPacket.WriteInt(10);
                outPacket.WriteInt(0);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
