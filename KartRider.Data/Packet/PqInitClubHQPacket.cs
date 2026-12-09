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
    /// <summary>处理 <see cref="PacketName.PqInitClubHQPacket"/> 数据包。</summary>
    internal sealed class PqInitClubHQPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqInitClubHQPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            string nickname = session.Client.Nickname;
            ClubInfo club = ClubStore.GetByNickname(nickname);
            using (OutPacket outPacket = new OutPacket("PrInitClubHQPacket"))
            {
                ClubPackets.WriteUpgradeConditions(outPacket, club, riderCenter: false);
                outPacket.WriteUInt(ClubStore.RenameCost);
                outPacket.WriteUInt(ClubStore.MarkChangeCost);
                // 2 会禁用总部的升级、改名和徽章按钮；满级由下一等级为 0 表示。
                outPacket.WriteInt(ClubStore.CanManage(club, nickname) ? 0 : 2);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
