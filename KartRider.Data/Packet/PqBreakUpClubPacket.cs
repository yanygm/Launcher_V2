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
            // 兼容先写俱乐部 ID 的旧格式；两个顺序都必须通过会长校验。
            if (action > 1 && clubId <= 1)
            {
                (action, clubId) = ((int)clubId, (uint)action);
            }
            string nickname = session.Client.Nickname;
            int result = action switch
            {
                0 when ClubStore.Dissolve(clubId, nickname) => 0,
                // 服务端不保留预约。允许会长清掉客户端缓存的预约状态，随后可再次申请解散。
                1 when ClubStore.IsLeader(ClubStore.Get(clubId), nickname) => 2,
                _ => 3,
            };
            using (OutPacket outPacket = new OutPacket("PrBreakUpClubPacket"))
            {
                // 客户端先读取解散预约时间，再读取结果。
                outPacket.WriteDateTime(DateTime.MinValue);
                // 1 表示已提交解散申请，2 表示已取消申请；立即解散用 0。
                outPacket.WriteInt(result);
                session.Client.Send(outPacket);
            }
            Log.Info($"[Club] {nickname} 解散俱乐部请求：俱乐部={clubId}，操作={action}，结果={result}");
            return true;
        }
    }
}
