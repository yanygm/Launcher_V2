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
    /// <summary>处理 <see cref="PacketName.PqClubInitFirstPacket"/> 数据包。</summary>
    internal sealed class PqClubInitFirstPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqClubInitFirstPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            ClubInfo club = ClubStore.GetByNickname(session.Client.Nickname);
            var members = ClubPackets.GetCrewPage(club?.Members, 0);
            using (OutPacket outPacket = new OutPacket("PrClubInitFirstPacket"))
            {
                ClubPackets.WriteClubInfo(outPacket, club);
                ClubPackets.WriteRecordCounts(outPacket, club);
                outPacket.WriteInt(members.Length);
                foreach (ClubMember member in members) ClubPackets.WriteMember(outPacket, club, member);
                ClubPackets.WriteMember(outPacket, club, ClubStore.GetMember(club, session.Client.Nickname));
                outPacket.WriteInt(0);
                outPacket.WriteLong(club?.DisplayRevision ?? 0);
                outPacket.WriteDateTime(DateTime.Now);
                outPacket.WriteInt(0);
                outPacket.WriteLong(club?.DisplayRevision ?? 0);
                outPacket.WriteLong(ClubStore.CanManage(club, session.Client.Nickname) ? club.WaitingRevision : 0);
                outPacket.WriteInt(0);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
