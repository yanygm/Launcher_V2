using KartRider.IO.Packet;
using KartRider.Logging;
using KartRider_PacketName;

namespace KartRider.Packet
{
    /// <summary>处理 <see cref="PacketName.PqChangeClubAutoJoinStatePacket"/> 数据包。</summary>
    internal sealed class PqChangeClubAutoJoinStatePacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqChangeClubAutoJoinStatePacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            // 客户端发送一个状态字节；同时兼容带俱乐部编号的旧私服格式。
            int length = inPacket.Available;
            uint clubId = length == 5 ? inPacket.ReadUInt() : 0u;
            byte requested = length is 1 or 5 ? inPacket.ReadByte() : byte.MaxValue;
            string nickname = session.Client.Nickname;
            ClubInfo club = ClubStore.Resolve(clubId, nickname);
            bool ok = club != null && ClubStore.SetAutoJoin(club.Id, nickname, requested);
            byte saved = club == null ? (byte)0 : ClubStore.Get(club.Id)?.AutoJoin ?? 0;
            if (!ok)
                Log.Debug($"[Club] {nickname} 修改自动加入失败：俱乐部={club?.Id ?? clubId}，请求字节数={length}，保存状态={saved}");
            using (OutPacket outPacket = new OutPacket("PrChangeClubAutoJoinStatePacket"))
            {
                // 修改回包与查询回包顺序不同：先状态，再写结果。
                outPacket.WriteByte(saved);
                outPacket.WriteInt(ok ? 0 : 1);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
