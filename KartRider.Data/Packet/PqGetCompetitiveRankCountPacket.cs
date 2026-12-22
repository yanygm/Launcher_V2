using KartRider.IO.Packet;
using KartRider_PacketName;
using System;
using System.Linq;

namespace KartRider.Packet
{
    internal sealed class PqGetCompetitiveRankCountPacket : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqGetCompetitiveRankCountPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            string nickname = inPacket.Available >= 4 ? inPacket.ReadString().Trim() : "";
            byte scope = inPacket.Available >= 1 ? inPacket.ReadByte() : (byte)0;
            int count = CompetitiveRanking.VisibleStandings(DateTime.Now, scope)
                .Count(player => player.Nickname.Contains(nickname, StringComparison.OrdinalIgnoreCase));
            using var packet = new OutPacket("PrGetCompetitiveRankCountPacket");
            packet.WriteInt(count);
            packet.WriteByte(scope);
            session.Client.Send(packet);
            return true;
        }
    }
}
