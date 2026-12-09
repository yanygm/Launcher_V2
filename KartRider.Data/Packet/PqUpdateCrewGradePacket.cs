using KartRider.IO.Packet;
using KartRider_PacketName;

namespace KartRider.Packet
{
    /// <summary>调整成员职位：请求 = int 俱乐部编号 + uint 用户编号 + short 新职位 + short 保留。</summary>
    internal sealed class PqUpdateCrewGradePacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqUpdateCrewGradePacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            uint userNo = inPacket.ReadUInt();
            short previousGrade = inPacket.ReadShort();
            short grade = inPacket.ReadShort();
            bool ok = ClubStore.UpdateGrade(session.Client.Nickname, userNo, previousGrade, grade);

            using (OutPacket outPacket = new OutPacket("PrUpdateCrewGradePacket"))
            {
                outPacket.WriteInt(ok ? 0 : 1);
                outPacket.WriteShort(ok ? grade : previousGrade);
                outPacket.WriteShort(0);
                outPacket.WriteShort(0);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
