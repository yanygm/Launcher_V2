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
    /// <summary>处理 <see cref="PacketName.PqGetUserWaitingJoinClubPacket"/> 数据包。</summary>
    internal sealed class PqGetUserWaitingJoinClubPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqGetUserWaitingJoinClubPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            // 1 表示无申请；0 才会让客户端读取待审批俱乐部，并在创建前提示取消申请。
            var applied = ClubStore.GetAppliedClubs(session.Client.Nickname);
            ClubInfo club = applied.Count == 0 ? null : applied[0];
            using (OutPacket outPacket = new OutPacket("PrGetUserWaitingJoinClubPacket"))
            {
                outPacket.WriteInt(club == null ? 1 : 0);
                outPacket.WriteUInt(club?.Id ?? 0);
                outPacket.WriteString(club?.Name ?? "");
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
