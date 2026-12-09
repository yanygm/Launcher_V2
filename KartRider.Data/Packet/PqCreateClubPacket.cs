using KartRider.IO.Packet;
using KartRider.Logging;
using KartRider_PacketName;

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
            ClubInfo club = ClubStore.Create(nickname, name, intro, logo, line, out uint lucci, out ClubCreateResult result);
            if (club == null)
            {
                Log.Info($"[Club] {nickname} 创建俱乐部失败：{name}，结果={result}，剩余Lucci={lucci}");
                SendCreateResult(session, 0, lucci, result);
                return true;
            }

            using (OutPacket outPacket = new OutPacket("PrNewCareerNoticePacket"))
            {
                session.Client.Send(outPacket);
            }
            SendCreateResult(session, club.Id, lucci, result);
            Log.Info($"[Club] {nickname} 创建俱乐部 {club.Id} {club.Name}，扣费={ClubStore.CreateCost}，剩余Lucci={lucci}");
            return true;
        }

        private static void SendCreateResult(SessionGroup session, uint clubId, uint lucci, ClubCreateResult result)
        {
            using (OutPacket outPacket = new OutPacket("PrCreateClubPacket"))
            {
                outPacket.WriteUInt(clubId);
                // 客户端只读 3 个整数：第二个刷新金币，第三个决定是否创建成功。
                outPacket.WriteUInt(lucci);
                outPacket.WriteInt((int)result);
                session.Client.Send(outPacket);
            }
        }
    }
}
