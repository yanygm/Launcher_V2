using KartRider.IO.Packet;
using KartRider_PacketName;

namespace KartRider.Packet
{
    /// <summary>查询指定俱乐部信息：请求体 int 俱乐部编号，应答与 PrInitClubInfoPacket 同结构。</summary>
    internal sealed class PqGetClubInfoPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqGetClubInfoPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            uint clubId = inPacket.ReadUInt();
            ClubInfo club = ClubStore.Get(clubId);
            using (OutPacket outPacket = new OutPacket("PrGetClubInfoPacket"))
            {
                ClubMember applicant = club?.Waiting.Find(m => string.Equals(m.Nickname, session.Client.Nickname,
                    System.StringComparison.OrdinalIgnoreCase));
                ClubPackets.WriteClubInfo(outPacket, club, applied: applicant != null);
                outPacket.WriteDateTime(applicant?.JoinDate ?? System.DateTime.MinValue);
                outPacket.WriteDateTime(System.DateTime.Now);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
