using KartRider.IO.Packet;
using KartRider.Logging;
using KartRider_PacketName;

namespace KartRider.Packet
{
    internal sealed class PqUpgradeRiderCenterPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqUpgradeRiderCenterPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            byte targetLevel = inPacket.Available == 1 ? inPacket.ReadByte() : (byte)0;
            // 客户端先查询 4 级，再申请升到 5 级。官服升级回包未知，先试回失败码和推定的原等级。
            byte previousLevel = targetLevel is >= 2 and <= 5 ? (byte)(targetLevel - 1) : (byte)0;
            const int probeResult = 1;
            using var reply = new OutPacket("PrUpgradeRiderCenterPacket");
            reply.WriteInt(probeResult);
            reply.WriteByte(previousLevel);
            session.Client.Send(reply);
            Log.Info($"[Club] {session.Client.Nickname} 车手中心升级试回：目标={targetLevel}，结果={probeResult}，推定当前等级={previousLevel}");
            return true;
        }
    }
}
