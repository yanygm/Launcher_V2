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
    /// <summary>处理 <see cref="PacketName.PqBreakUpClubPacket"/> 数据包。</summary>
    internal sealed class PqBreakUpClubPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqBreakUpClubPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            uint ClubID = inPacket.ReadUInt();
            // IDA: PqBreakUpClubPacket = int + int
            if (inPacket.Available >= 4) inPacket.ReadInt();
            // 只有会长能解散，且只解散请求里指定的那一个俱乐部
            bool ok = ClubStore.Dissolve(ClubID, session.Client.Nickname);
            using (OutPacket outPacket = new OutPacket("PrBreakUpClubPacket"))
            {
                outPacket.WriteInt(ok ? 0 : 1);
                outPacket.WriteUInt(ClubID);
                session.Client.Send(outPacket);
            }
            Log.Info($"[Club] {session.Client.Nickname} 解散俱乐部 {ClubID}: {(ok ? "成功" : "失败")}");
            return true;
        }
    }
}
