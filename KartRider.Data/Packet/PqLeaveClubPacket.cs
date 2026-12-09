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
    /// <summary>处理 <see cref="PacketName.PqLeaveClubPacket"/> 数据包。</summary>
    internal sealed class PqLeaveClubPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqLeaveClubPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            uint ClubID = inPacket.ReadUInt();
            // 只退出请求里指定的俱乐部，不清理玩家在其它俱乐部的申请记录之外的资料
            bool ok = ClubID != 0 && ClubStore.Leave(session.Client.Nickname, ClubID);
            using (OutPacket outPacket = new OutPacket("PrLeaveClubPacket"))
            {
                outPacket.WriteInt(ok ? 48 : 0);
                outPacket.WriteByte((byte)(ok ? 0 : 1));
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
