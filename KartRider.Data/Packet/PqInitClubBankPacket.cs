using KartRider;
using KartRider.Common.Network;
using KartRider.IO.Packet;
using KartRider_PacketName;

namespace KartRider.Packet
{
    /// <summary>处理 <see cref="PacketName.PqInitClubBankPacket"/> 数据包。</summary>
    internal sealed class PqInitClubBankPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqInitClubBankPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            string nickname = session.Client.Nickname;
            ClubInfo club = ClubStore.GetByNickname(nickname);

            using (OutPacket outPacket = new OutPacket("PrInitClubBankPacket"))
            {
                outPacket.WriteUInt(club?.Bank ?? 0);
                outPacket.WriteUInt(ClubStore.GetMember(club, nickname)?.Donated ?? 0);
                ClubPackets.WriteDonationHistory(outPacket, club);
                outPacket.WriteInt(4);
                outPacket.WriteInt(1);
                outPacket.WriteInt(3);
                outPacket.WriteInt(5);
                outPacket.WriteInt(10);
                outPacket.WriteInt(0);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
