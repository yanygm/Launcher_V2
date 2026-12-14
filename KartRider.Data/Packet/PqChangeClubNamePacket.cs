using System.Text;
using KartRider.IO.Packet;
using KartRider_PacketName;

namespace KartRider.Packet
{
    internal sealed class PqChangeClubNamePacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqChangeClubNamePacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            string nickname = session.Client.Nickname;
            ClubInfo club = ClubStore.GetByNickname(nickname);
            ClubEditResult result = ClubEditResult.Unavailable;
            if (club != null && TryReadName(inPacket, out string oldName) && TryReadName(inPacket, out string newName))
            {
                result = ClubStore.ChangeName(club.Id, nickname, oldName, newName);
                club = ClubStore.Get(club.Id);
            }

            using var reply = new OutPacket("PrChangeClubNamePacket");
            reply.WriteString(club?.Name ?? "");
            reply.WriteUInt(club?.Bank ?? 0);
            reply.WriteInt((int)result);
            session.Client.Send(reply);
            // 改名应答只更新改名对话框。会馆通过完整资料更新同 ID 的俱乐部名称。
            if (result == ClubEditResult.Ok && club != null)
                PqInitClubInfoPacket.SendClubInfo(session, club);
            return true;
        }

        private static bool TryReadName(InPacket packet, out string name)
        {
            name = "";
            if (packet.Available < 4) return false;
            int length = packet.ReadInt();
            if (length < 0 || length > packet.Available / 2) return false;
            name = Encoding.Unicode.GetString(packet.ReadBytes(length * 2));
            return true;
        }
    }
}
