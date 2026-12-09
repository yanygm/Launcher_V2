using KartRider.IO.Packet;
using KartRider_PacketName;

namespace KartRider.Packet
{
    /// <summary>获取待审批成员列表：请求 = int 俱乐部编号 + int 页码。</summary>
    internal sealed class PqGetClubWaitingCrewListPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqGetClubWaitingCrewListPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            uint clubId = inPacket.ReadUInt();
            int page = inPacket.ReadInt();
            ClubInfo club = ClubStore.Get(clubId);
            bool canManage = ClubStore.CanManage(club, session.Client.Nickname);
            var members = ClubPackets.GetCrewPage(canManage ? club.Waiting : null, page);

            using (OutPacket outPacket = new OutPacket("PrGetClubWaitingCrewListPacket"))
            {
                outPacket.WriteInt(members.Length);
                foreach (ClubMember member in members) ClubPackets.WriteWaitingMember(outPacket, member);
                outPacket.WriteInt(canManage ? club.Waiting.Count : 0);
                outPacket.WriteInt(0);
                outPacket.WriteLong(canManage ? club.WaitingRevision : 0);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
