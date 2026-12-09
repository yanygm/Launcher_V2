using KartRider.IO.Packet;
using KartRider_PacketName;

namespace KartRider.Packet
{
    /// <summary>审批入会申请：请求 = int 俱乐部编号 + uint 用户编号 + int 结果（0 同意 / 1 拒绝）。</summary>
    internal sealed class PqWaitingCrewProcessPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqWaitingCrewProcessPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            uint userNo = inPacket.ReadUInt();
            int result = inPacket.ReadInt();
            bool ok = result is 0 or 1 && ClubStore.ProcessWaiting(session.Client.Nickname, userNo, result == 0);

            using (OutPacket outPacket = new OutPacket("PrWaitingCrewProcessPacket"))
            {
                outPacket.WriteInt(unchecked((int)userNo));
                outPacket.WriteInt(ok ? result : 2);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
