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
    /// <summary>处理 <see cref="PacketName.PqMissionAttendUserStatePacket"/> 数据包。</summary>
    internal sealed class PqMissionAttendUserStatePacket : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqMissionAttendUserStatePacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            using (OutPacket outPacket = new OutPacket("PrMissionAttendUserStatePacket"))
            {
                byte state = MissionAttendance.UserState(DateTime.Now);
                outPacket.WriteByte(state);
                outPacket.WriteByte(state == 0 ? (byte)0 : (byte)1);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
