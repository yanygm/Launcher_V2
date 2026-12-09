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
    /// <summary>处理 <see cref="PacketName.PqCheckClubDirtyTimePacket"/> 数据包。</summary>
    internal sealed class PqCheckClubDirtyTimePacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqCheckClubDirtyTimePacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            string nickname = session.Client.Nickname;
            ClubInfo club = ClubStore.GetByNickname(nickname);
            long revision = club?.DisplayRevision ?? 0;
            using (OutPacket outPacket = new OutPacket("PrCheckClubDirtyTimePacket"))
            {
                outPacket.WriteLong(revision);
                outPacket.WriteDateTime(DateTime.Now);
                outPacket.WriteInt(0);
                outPacket.WriteLong(revision);
                outPacket.WriteLong(ClubStore.CanManage(club, nickname) ? club.WaitingRevision : 0);
                outPacket.WriteBytes(new byte[16]);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
