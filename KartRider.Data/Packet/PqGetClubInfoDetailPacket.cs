using KartRider.IO.Packet;
using KartRider_PacketName;

namespace KartRider.Packet
{
    internal sealed class PqGetClubInfoDetailPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqGetClubInfoDetailPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            uint clubId = inPacket.ReadUInt();
            using var reply = new OutPacket("PrGetClubInfoDetailPacket");
            reply.WriteUInt(clubId);
            reply.WriteString(ClubStore.Get(clubId)?.Intro ?? "");
            session.Client.Send(reply);
            return true;
        }
    }
}
