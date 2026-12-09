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
    /// <summary>处理 <see cref="PacketName.PqCreateClubPacket"/> 数据包。</summary>
    internal sealed class PqCreateClubPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqCreateClubPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            string name = inPacket.ReadString();
            string intro = inPacket.ReadString();
            int logo = inPacket.ReadInt();
            // IDA: PqCreateClubPacket = string + string + int + int
            int line = inPacket.Available >= 4 ? inPacket.ReadInt() : 0;
            string nickname = session.Client.Nickname;
            ClubInfo club = ClubStore.Create(nickname, name, intro, logo, line, out uint lucci);
            if (club == null)
            {
                Log.Info($"[Club] {nickname} 创建俱乐部失败：{name}");
                SendCreateResult(session, 0, line, 1, lucci);
                return true;
            }

            using (OutPacket outPacket = new OutPacket("PrNewCareerNoticePacket"))
            {
                session.Client.Send(outPacket);
            }
            SendCreateResult(session, club.Id, club.Line, 0, lucci);
            Log.Info($"[Club] {nickname} 创建俱乐部 {club.Id} {club.Name}，扣费={ClubStore.CreateCost}，剩余Lucci={lucci}");
            return true;
        }

        private static void SendCreateResult(SessionGroup session, uint clubId, int line, int result, uint lucci)
        {
            using (OutPacket outPacket = new OutPacket("PrCreateClubPacket"))
            {
                outPacket.WriteUInt(clubId);
                outPacket.WriteInt(line);
                outPacket.WriteInt(result);   // 0=成功，1=失败
                outPacket.WriteUInt(lucci);   // 剩余金币，客户端据此刷新显示
                session.Client.Send(outPacket);
            }
        }
    }
}
