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
            // 请求：int 俱乐部编号 + byte 状态（兼容只有 byte 的旧客户端）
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
                outPacket.WriteInt(ok ? 0 : 1);
                outPacket.WriteByte(saved);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
