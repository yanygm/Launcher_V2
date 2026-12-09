using KartRider.IO.Packet;
using KartRider_PacketName;

namespace KartRider.Packet
{
    internal sealed class PqChangeClubMarkPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqChangeClubMarkPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            string nickname = session.Client.Nickname;
            ClubInfo club = ClubStore.GetByNickname(nickname);
            ClubEditResult result = ClubEditResult.Unavailable;
            if (club != null && inPacket.Available is 8 or 16)
            {
                int oldLogo = inPacket.ReadInt();
                int logo = inPacket.ReadInt();
                int oldLine = inPacket.Available == 8 ? inPacket.ReadInt() : club.Line;
                int line = inPacket.Available == 4 ? inPacket.ReadInt() : club.Line;
                result = ClubStore.ChangeMark(club.Id, nickname, oldLogo, logo, oldLine, line);
                club = ClubStore.Get(club.Id);
            }

            using var reply = new OutPacket("PrChangeClubMarkPacket");
            reply.WriteInt(club?.Logo ?? 0);
            reply.WriteInt(club?.Line ?? 0);
            reply.WriteUInt(club?.Bank ?? 0);
            reply.WriteInt((int)result);
            session.Client.Send(reply);
            return true;
        }
    }
}
