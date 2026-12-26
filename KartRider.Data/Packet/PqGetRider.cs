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
    /// <summary>处理 <see cref="PacketName.PqGetRider"/> 数据包。</summary>
    internal sealed class PqGetRider : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqGetRider;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            // IDA: PqGetRider = ushort
            if (inPacket.Available >= 2) inPacket.ReadUShort();
            // 进入角色时先同步赛事通知。这里只发送空通知，排位奖励由登录结算处理。
            foreach (string name in new[] { "PrSeasonGrandprixRewardPacket", "PrSeasonTierMatchingRewardPacket",
                "PrSeasonVersusModeRewardPacket", "PrSimGameRankRewardPacket" })
            {
                using var reward = new OutPacket(name);
                reward.WriteInt(0);
                session.Client.Send(reward);
            }
            using (var reward = new OutPacket("PrCompetitiveRewardPacket"))
            {
                // 无通知样本为 18 个零字节，不能用个人排名的 FF 段位填充。
                reward.WriteBytes(new byte[18]);
                session.Client.Send(reward);
            }
            NewRider.LoadItemData(session, session.Client.Nickname);
            return true;
        }
    }
}
