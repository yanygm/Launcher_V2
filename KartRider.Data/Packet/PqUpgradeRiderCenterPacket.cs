using KartRider.IO.Packet;
using KartRider_PacketName;

namespace KartRider.Packet
{
    internal sealed class PqUpgradeRiderCenterPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqUpgradeRiderCenterPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            byte targetLevel = inPacket.Available == 1 ? inPacket.ReadByte() : (byte)0;
            ClubStore.Upgrade(session.Client.Nickname, targetLevel, riderCenter: true);
            using var reply = new OutPacket("PrUpgradeRiderCenterPacket");
            reply.WriteByte(0);
            session.Client.Send(reply);
            return true;
        }
    }
}
