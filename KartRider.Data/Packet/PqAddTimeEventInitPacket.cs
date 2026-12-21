using KartRider.IO.Packet;
using KartRider_PacketName;

namespace KartRider.Packet
{
    internal sealed class PqAddTimeEventInitPacket : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqAddTimeEventInitPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            OnlineTimeEvent.Init(session);
            return true;
        }
    }
}
