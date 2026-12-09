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
    /// <summary>处理 <see cref="PacketName.PqGetClubListCountPacket"/> 数据包。</summary>
    internal sealed class PqGetClubListCountPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqGetClubListCountPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            // 官服这里直接以 UTF-16 字符数开头，没有前置搜索类型。
            string keyword = inPacket.ReadString();
            ClubStore.GetPage(keyword, 0, int.MaxValue, out int total);
            using (OutPacket outPacket = new OutPacket("PrGetClubListCountPacket"))
            {
                outPacket.WriteInt(total);                 // 已创建的全部俱乐部数
                outPacket.WriteInt(1);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
