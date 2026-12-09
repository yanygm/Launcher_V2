using KartRider.IO.Packet;
using KartRider_PacketName;
using System;

namespace KartRider.Packet
{
    /// <summary>查询俱乐部自动入会状态：官服应答 = int 结果 + byte 状态。</summary>
    internal sealed class PqGetClubAutoJoinStatePacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqGetClubAutoJoinStatePacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            uint clubId = inPacket.Available >= 4 ? inPacket.ReadUInt() : 0u;
            ClubInfo club = ClubStore.Resolve(clubId, session.Client.Nickname);
            using (OutPacket outPacket = new OutPacket("PrGetClubAutoJoinStatePacket"))
            {
                outPacket.WriteInt(club == null ? 0 : 1);
                outPacket.WriteByte(club == null ? (byte)0 : club.AutoJoin);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
