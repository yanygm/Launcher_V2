using KartRider.IO.Packet;
using KartRider_PacketName;
using Profile;

namespace KartRider.Packet
{
    /// <summary>申请加入俱乐部：请求体只有 int 俱乐部编号。</summary>
    internal sealed class PqJoinClubPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqJoinClubPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            uint clubId = inPacket.ReadUInt();
            ClubInfo club = ClubStore.Get(clubId);
            ClubJoinResult result = club == null
                ? ClubJoinResult.NotFound
                : ClubStore.Apply(clubId, session.Client.Nickname);

            using (OutPacket outPacket = new OutPacket("PrJoinClubPacket"))
            {
                outPacket.WriteUInt(club == null ? clubId : club.Id);
                outPacket.WriteString(club == null ? "" : club.Name);
                outPacket.WriteByte((byte)(club?.Level ?? 0));
                outPacket.WriteByte((byte)(club == null ? 0 : 1));
                outPacket.WriteInt(result == ClubJoinResult.Ok ? 1 : 1 + (int)result);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
