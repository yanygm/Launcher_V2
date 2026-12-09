using KartRider.IO.Packet;
using KartRider.Logging;
using KartRider_PacketName;

namespace KartRider.Packet
{
    /// <summary>处理 <see cref="PacketName.PqClubSupportPacket"/> 数据包。</summary>
    internal sealed class PqClubSupportPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqClubSupportPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            uint amount = inPacket.Available >= sizeof(uint) ? inPacket.ReadUInt() : 0;
            string nickname = session.Client.Nickname;
            int result = ClubStore.Donate(nickname, amount, out ClubInfo club, out uint remaining);

            using (OutPacket outPacket = new OutPacket("PrClubSupportPacket"))
            {
                // 官服捐助 1 档：PrGetRider 1582354 → PrClubSupportPacket 1572354。
                outPacket.WriteUInt(remaining);
                outPacket.WriteUInt(club?.Bank ?? 0);
                outPacket.WriteUInt(result == 0 ? amount : 0);
                outPacket.WriteUInt(result == 0 ? ClubStore.GetMember(club, nickname).Donated : 0);
                ClubPackets.WriteDonationHistory(outPacket, result == 0 ? club : null);
                outPacket.WriteInt(result);
                session.Client.Send(outPacket);
            }
            Log.Info($"[Club] {nickname} 捐助 {amount}，结果={result}，剩余Lucci={remaining}，俱乐部资金={club?.Bank ?? 0}");
            return true;
        }
    }
}
