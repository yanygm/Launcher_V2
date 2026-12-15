using KartRider.Logging;
using KartRider.IO.Packet;
using KartRider_PacketName;
using Profile;

namespace KartRider.Packet
{
    /// <summary>处理 <see cref="PacketName.PqInitClubInfoPacket"/> 数据包。</summary>
    /// <remarks>
    /// 应答结构按客户端 IDA 反编译逐字段对齐：
    ///   ClubInfo 序列化 sub_14044CAD0 + PrInitClubInfoPacket 序列化 sub_14044A3B0
    ///   顺序：u32、string、u16、u16、u8、u8、u32、string、u32、u32、u32、u16、u16、
    ///         string、u32、u32、u32、u32、u32、u32、u32，最后追加 4 字节 + 8 字节。
    /// 之前多写了一个 u8（应为 u16）并且缺了结尾 12 字节，客户端解析错位后俱乐部界面打不开，
    /// 会退回单人游戏界面。
    /// </remarks>
    internal sealed class PqInitClubInfoPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqInitClubInfoPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            string nickname = session.Client.Nickname;
            ClubInfo club = ClubStore.GetByNickname(nickname);
            ClubInfo application = club == null ? ClubStore.GetPendingApplication(nickname) : null;
            SendClubInfo(session, club ?? application, applied: application != null);
            return true;
        }

        internal static void SendClubInfo(SessionGroup session, ClubInfo club, bool applied = false)
        {
            using (OutPacket outPacket = new OutPacket("PrInitClubInfoPacket"))
            {
                // 官服：正式成员=0，待审批=1（附申请目标资料），两者均无=2。
                ClubPackets.WriteClubInfo(outPacket, club, applied);
                outPacket.WriteLong(club?.DisplayRevision ?? 0);
                session.Client.Send(outPacket);
            }
        }
    }
}
