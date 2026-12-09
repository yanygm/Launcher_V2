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
    /// <summary>处理 <see cref="PacketName.PqBlockWordLogPacket"/> 数据包。</summary>
    internal sealed class PqBlockWordLogPacket : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqBlockWordLogPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            // 官服 PqBlockWordLogPacket 结构（按抓包 15:50:19 对齐）：
            //   int hashLen + hash 二进制(hashLen 字节) + string + string
            // 第一个字段是 14 字节的二进制 hash（53 02 ...），不是 UTF-16 字符串。
            // 旧代码用 ReadString() 会把 14 当成字符数去读 28 字节，导致 OverflowException。
            if (inPacket.Available >= 4)
            {
                int hashLen = inPacket.ReadInt();
                if (hashLen < 0) hashLen = 0;
                if (hashLen > 0 && inPacket.Available >= hashLen)
                    inPacket.Skip(hashLen);
            }
            if (inPacket.Available >= 4) inPacket.ReadString();
            if (inPacket.Available >= 4) inPacket.ReadString();
            return true;
        }
    }
}
