using KartRider.Common.Network;
using KartRider.IO.Packet;
using KartRider.Logging;
using KartRider_PacketName;
using System;
using System.Collections.Generic;

namespace KartRider.Packet
{
    /// <summary>处理 <see cref="PacketName.PqSearchClubListPacket"/> 数据包。</summary>
    internal sealed class PqSearchClubListPacket : ClubPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqSearchClubListPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            // 官服请求：int 每页条数 + int 页码 + string 搜索关键字 + int 搜索类型
            int pageSize = inPacket.Available >= 4 ? System.Math.Clamp(inPacket.ReadInt(), 1, 15) : 15;
            int page = inPacket.Available >= 4 ? inPacket.ReadInt() : 0;
            string keyword = inPacket.Available >= 4 ? inPacket.ReadString() : "";
            int searchType = inPacket.Available >= 4 ? inPacket.ReadInt() : 0;
            List<ClubInfo> clubs = searchType == 0 ? ClubStore.GetPage(keyword, page, pageSize, out _) : new List<ClubInfo>();

            using (OutPacket outPacket = new OutPacket("PrSearchClubListPacket"))
            {
                // 第一个 int = 本页实际返回的记录数（不是请求的 pageSize）。
                // 官服搜索“哈哈哈测”请求 pageSize=15 但只匹配 1 条，回包第一个 int 就是 1。
                outPacket.WriteInt(clubs.Count);

                // ===== 官服逐字节验证过的记录布局（俱乐部捐助.log / 无俱乐部.log / 加入俱乐部和取消加入.log）=====
                // 每条记录（ clubId 字段一直存在，之前几轮误删导致列表空白/错位）：
                //   int clubId                 ← 客户端拿它发 PqJoinClubPacket（官服 57824 = 包内 clubId）
                //   WriteString(name)          // int 字符数 + UTF-16LE
                //   byte level
                //   int x5  [MaxMembers, WeeklyActivity, MaxActivity(活跃上限), Logo, v4]
                //   WriteString(leader)
                //   int memberCount
                //   4B WriteDateTime
                //   WriteString(intro)
                //   7B tail (byte0 标志 / byte1 等级 / uint32 累计活跃度 / byte6 标志)
                // 包尾 1 byte。
                foreach (ClubInfo club in clubs)
                {
                    // 直接引用俱乐部真实数据，不再 clamp/硬编码。
                    // 之前崩溃的真凶是缺 clubId 字段，不是字段值超范围——结构修好后
                    // clamp 反而导致同一俱乐部在目录列表显示 60300、在底部信息显示真实值，
                    // 两处不一致。v2 是活跃值上限，随等级配置（官服 level5=5000000、level1=1000000），
                    // 不用人数上限倒推；抓包中的 100、300、500 人俱乐部各有自己的配置。
                    outPacket.WriteUInt(club.Id);
                    outPacket.WriteString(club.Name ?? "");
                    outPacket.WriteByte((byte)club.Level);
                    outPacket.WriteInt(club.MaxMembers);            // v0
                    outPacket.WriteUInt(club.WeeklyActivity);       // v1 周活跃度当前值（大额，uint）
                    outPacket.WriteUInt(club.MaxActivity);          // v2 活跃值上限，从 JSON 读取（官服 level5=5000000）
                    // v3 = 俱乐部徽章 Logo id：官服 122 个不同俱乐部的 v3 全部落在 1~509
                    // （正好是 clubMark@cn.xml 的徽章 id 范围）。之前误判为“客户端不展示”
                    // 写 level*100=400，客户端就把 400 号绿色卡通渲染成徽章；写 0 则徽章空白。
                    outPacket.WriteInt(club.Logo);                  // v3 = Logo
                    outPacket.WriteInt(0);                          // v4 官服恒为 0
                    outPacket.WriteString(ClubStore.LeaderOf(club));
                    outPacket.WriteInt(club.Members.Count);
                    outPacket.WriteDateTime(club.CreatedAt);
                    outPacket.WriteString(club.Intro ?? "");

                    // 无俱乐部.log 中 48423 号俱乐部：这里的 25882600 与详情、
                    // 会馆的累计活跃度相同；前面的 200 是周活跃度。
                    outPacket.WriteByte(0);
                    outPacket.WriteByte((byte)ClubStore.GetRiderCenterLevel(club));
                    outPacket.WriteUInt(club.Activity);
                    outPacket.WriteByte(0);
                }
                outPacket.WriteByte(1);
                session.Client.Send(outPacket);
            }
            return true;
        }
    }
}
