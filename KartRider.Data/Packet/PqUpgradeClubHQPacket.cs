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
            ClubStore.Upgrade(session.Client.Nickname, targetLevel, riderCenter: false);
            using var reply = new OutPacket("PrUpgradeClubHQPacket");
            reply.WriteByte(0);
            session.Client.Send(reply);
            return true;
        }
    }
}
