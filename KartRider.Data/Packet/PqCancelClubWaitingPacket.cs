using KartRider.IO.Packet;
using KartRider_PacketName;

namespace KartRider.Packet
{
    /// <summary>取消入会申请：官服应答 = int 结果（1 成功）。</summary>
    internal sealed class PqCancelClubWaitingPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqCancelClubWaitingPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            bool ok = ClubStore.CancelApply(inPacket.ReadUInt(), session.Client.Nickname);
            using (OutPacket outPacket = new OutPacket("PrCancelClubWaitingPacket"))
            {
                outPacket.WriteInt(ok ? 1 : 0);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
