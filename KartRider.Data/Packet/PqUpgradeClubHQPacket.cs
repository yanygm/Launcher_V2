using KartRider.IO.Packet;
using KartRider_PacketName;

namespace KartRider.Packet
{
    internal sealed class PqUpgradeClubHQPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqUpgradeClubHQPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            byte targetLevel = inPacket.Available == 1 ? inPacket.ReadByte() : (byte)0;
            string nickname = session.Client.Nickname;
            bool upgraded = ClubStore.Upgrade(nickname, targetLevel, riderCenter: false);
            ClubInfo club = ClubStore.GetByNickname(nickname);
            using var reply = new OutPacket("PrUpgradeClubHQPacket");
            reply.WriteByte(0);
            ClubPackets.WriteUpgradeConditions(reply, club, riderCenter: false);
            reply.WriteUInt(club?.Activity ?? 0);
            reply.WriteUInt(club?.Bank ?? 0);
            reply.WriteInt(upgraded ? 0 : 1);
            session.Client.Send(reply);
            return true;
        }
    }
}
