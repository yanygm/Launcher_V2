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
    /// <summary>处理 <see cref="PacketName.PqInitClubPacket"/> 数据包。</summary>
    internal sealed class PqInitClubPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqInitClubPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            // 是否已有俱乐部只认 ClubStore：玩家资料里的 ClubCode/ClubName 是同步展示字段，
            // 旧存档可能带着默认值，且此时真实俱乐部还未创建，不能用它判定入会。
            bool inClub = ClubStore.GetByNickname(session.Client.Nickname) != null;
            using (OutPacket outPacket = new OutPacket("PrInitClubPacket"))
            {
                outPacket.WriteInt(inClub ? 1 : 0);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
