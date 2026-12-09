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
    /// <summary>处理 <see cref="PacketName.PqCheckCreateClubConditionPacket"/> 数据包。</summary>
    internal sealed class PqCheckCreateClubConditionPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqCheckCreateClubConditionPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            // 官服：0=可以创建，2=已有俱乐部不能创建
            string nickname = session.Client.Nickname;
            int result = ClubStore.GetByNickname(nickname) != null ? 2 :
                (ClubStore.HasLeaveCooldown(nickname) || ClubStore.GetAppliedClubs(nickname).Count != 0 ? 1 : 0);
            using (OutPacket outPacket = new OutPacket("PrCheckCreateClubConditionPacket"))
            {
                outPacket.WriteInt(result);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
