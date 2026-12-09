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
    /// <summary>处理 <see cref="PacketName.PqInitClubHousePacket"/> 数据包。</summary>
    internal sealed class PqInitClubHousePacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqInitClubHousePacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            ClubInfo club = ClubStore.GetByNickname(session.Client.Nickname);
            using (OutPacket outPacket = new OutPacket("PrInitClubHousePacket"))
            {
                outPacket.WriteString(club == null ? "" : club.Name);
                outPacket.WriteByte((byte)(club?.Level ?? 0));
                outPacket.WriteByte((byte)ClubStore.GetRiderCenterLevel(club));
                outPacket.WriteInt(club?.Members.Count ?? 0);
                outPacket.WriteInt(club?.MaxMembers ?? 0);
                outPacket.WriteUInt(club?.Activity ?? 0);
                outPacket.WriteUInt(club?.Bank ?? 0);
                outPacket.WriteInt(club?.Logo ?? 0);
                outPacket.WriteInt(club?.Line ?? 0);
                outPacket.WriteLong(0);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
