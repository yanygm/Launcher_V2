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
    /// <summary>处理 <see cref="PacketName.PqChangeClubIntroPacket"/> 数据包。</summary>
    internal sealed class PqChangeClubIntroPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqChangeClubIntroPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            string intro = inPacket.ReadString();
            // IDA: PqChangeClubIntroPacket = string + int + int（最后一个是俱乐部编号）
            if (inPacket.Available >= 4) inPacket.ReadInt();
            uint clubId = inPacket.Available >= 4 ? inPacket.ReadUInt() : 0u;
            ClubInfo club = ClubStore.Resolve(clubId, session.Client.Nickname);
            bool ok = club != null && ClubStore.ChangeIntro(club.Id, session.Client.Nickname, intro);
            using (OutPacket outPacket = new OutPacket("PrChangeClubIntroPacket"))
            {
                outPacket.WriteInt(ok ? 0 : 1);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
