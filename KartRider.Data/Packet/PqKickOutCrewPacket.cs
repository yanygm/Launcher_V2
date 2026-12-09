using KartRider.IO.Packet;
using KartRider_PacketName;

namespace KartRider.Packet
{
    /// <summary>踢出成员：请求 = int 俱乐部编号 + uint 用户编号 + int 保留。</summary>
    internal sealed class PqKickOutCrewPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqKickOutCrewPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            uint clubId = inPacket.ReadUInt();
            uint userNo = inPacket.ReadUInt();
            if (inPacket.Available >= 4) inPacket.ReadInt();
            bool ok = ClubStore.Kick(clubId, session.Client.Nickname, userNo);

            using (OutPacket outPacket = new OutPacket("PrKickOutCrewPacket"))
            {
                outPacket.WriteUInt(userNo);
                outPacket.WriteInt(ok ? 0 : 1);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
