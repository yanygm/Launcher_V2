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
            string nickname = session.Client.Nickname;
            uint lucci = ProfileService.GetProfileConfig(nickname)?.Rider?.Lucci ?? 0;
            // 客户端：2=金币不足，4=本地俱乐部信息须刷新；冷却和待审批通过后续查询告知。
            int result = ClubStore.GetByNickname(nickname) != null ? 4 : lucci < ClubStore.CreateCost ? 2 : 0;
            using (OutPacket outPacket = new OutPacket("PrCheckCreateClubConditionPacket"))
            {
                outPacket.WriteInt(result);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
