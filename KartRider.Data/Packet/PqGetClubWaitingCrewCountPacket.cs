using KartRider.IO.Packet;
using KartRider_PacketName;

namespace KartRider.Packet
{
    /// <summary>处理 <see cref="PacketName.PqGetClubWaitingCrewCountPacket"/> 数据包。</summary>
    internal sealed class PqGetClubWaitingCrewCountPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqGetClubWaitingCrewCountPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            using (OutPacket outPacket = new OutPacket("PrGetClubWaitingCrewCountPacket"))
            {
                uint clubId = inPacket.Available >= 4 ? inPacket.ReadUInt() : 0u;
                ClubInfo club = ClubStore.Resolve(clubId, session.Client.Nickname);
                // 目录在提交申请前查询人数上限，申请人也需要读到真实的待审批总数。
                outPacket.WriteInt(club?.Waiting.Count ?? 0);
                outPacket.WriteInt(ClubStore.WaitingCapacity);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
