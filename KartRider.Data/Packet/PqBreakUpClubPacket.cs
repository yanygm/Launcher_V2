using System;
using KartRider.IO.Packet;
using KartRider.Logging;
using KartRider_PacketName;

namespace KartRider.Packet
{
    /// <summary>处理 <see cref="PacketName.PqBreakUpClubPacket"/> 数据包。</summary>
    internal sealed class PqBreakUpClubPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqBreakUpClubPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            // 客户端先写操作码（0=解散，1=取消解散申请），再写俱乐部 ID。
            bool complete = inPacket.Available >= 8;
            int action = complete ? inPacket.ReadInt() : -1;
            uint clubId = complete ? inPacket.ReadUInt() : 0;
            bool ok = action == 0 && ClubStore.Dissolve(clubId, session.Client.Nickname);
            using (OutPacket outPacket = new OutPacket("PrBreakUpClubPacket"))
            {
                // 客户端先读取解散预约时间，再读取结果。
                outPacket.WriteDateTime(DateTime.MinValue);
                // 1 表示已提交解散申请，2 表示已取消申请；立即解散用 0。
                outPacket.WriteInt(ok ? 0 : 3);
                session.Client.Send(outPacket);
            }
            Log.Info($"[Club] {session.Client.Nickname} 解散俱乐部 {clubId}，操作={action}: {(ok ? "成功" : "失败")}");
            return true;
        }
    }
}
