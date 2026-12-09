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
    /// <summary>处理 <see cref="PacketName.PqGetClubRealCrewListPacket"/> 数据包。</summary>
    internal sealed class PqGetClubRealCrewListPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqGetClubRealCrewListPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            ClubInfo club = ClubStore.Get(inPacket.ReadUInt());
            var members = ClubPackets.GetCrewPage(club?.Members, inPacket.ReadInt());
            using (OutPacket outPacket = new OutPacket("PrGetClubRealCrewListPacket"))
            {
                outPacket.WriteInt(members.Length);
                foreach (ClubMember member in members) ClubPackets.WriteMember(outPacket, club, member);
                outPacket.WriteInt(club?.Members.Count ?? 0);
                ClubPackets.WriteMember(outPacket, club, ClubStore.GetMember(club, session.Client.Nickname));
                outPacket.WriteInt(0);
                outPacket.WriteLong(club?.DisplayRevision ?? 0);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
