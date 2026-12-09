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
    /// <summary>处理 <see cref="PacketName.PqChangeClubMarkPacket"/> 数据包。</summary>
    internal sealed class PqChangeClubMarkPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqChangeClubMarkPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            int oldClubMark = inPacket.ReadInt();
            int newClubMark = inPacket.ReadInt();
            ClubInfo club = ClubStore.Resolve(0, session.Client.Nickname);
            bool ok = club != null && ClubStore.ChangeMark(club.Id, session.Client.Nickname, newClubMark);
            using (OutPacket outPacket = new OutPacket("PrChangeClubMarkPacket"))
            {
                outPacket.WriteInt(ok ? newClubMark : oldClubMark);
                outPacket.WriteInt(1000);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
