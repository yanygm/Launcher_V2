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
    /// <summary>处理 <see cref="PacketName.PqGetClubWaitingCrewCountPacket"/> 数据包。</summary>
    internal sealed class PqGetClubWaitingCrewCountPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqGetClubWaitingCrewCountPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            using (OutPacket outPacket = new OutPacket("PrGetClubWaitingCrewCountPacket"))
            {
                uint clubId = inPacket.Available >= 4 ? inPacket.ReadUInt() : 0u;
                ClubInfo club = ClubStore.Resolve(clubId, session.Client.Nickname);
                outPacket.WriteInt(ClubStore.CanManage(club, session.Client.Nickname) ? club.Waiting.Count : 0);
                outPacket.WriteInt(50);                    // 官服等待列表容量固定 50
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
