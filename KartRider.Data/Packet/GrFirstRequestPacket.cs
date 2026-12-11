using ExcData;
using KartRider;
using KartRider.Common.Network;
using KartRider.Common.Utilities;
using KartRider.IO.Packet;
using KartRider.Logging;
using KartRider_PacketName;
using Profile;
using RiderData;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Net;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml;
using System.Xml.Linq;
using static KartRider.MultyPlayer;

namespace KartRider.Packet
{
    /// <summary>处理 <see cref="PacketName.GrFirstRequestPacket"/> 数据包。</summary>
    internal sealed class GrFirstRequestPacket : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.GrFirstRequestPacket;

        protected override bool Handle(SessionGroup Parent, InPacket iPacket)
        {
            int roomId = RoomManager.TryGetRoomId(Parent.Client.Nickname);
            if (roomId == -1)
            {
                return true;
            }
            // 迷你道具赛（wire 51）：官服在进房后、槽位包之前先下发本局 5 个道具清单，
            // 客户端靠它切到迷你模式；缺这个包时客户端收到 GrSlotDataPacket 会直接闪退。
            var room = RoomManager.GetRoom(roomId);
            if (room != null)
            {
                lock (room.Sync)
                {
                    // 首个回房请求预选一次，后续玩家收到同一张图。
                    if (!room.Started && !room.CampaignPending && Volatile.Read(ref room.StartGate) == 0)
                        room.FavoriteTracks?.Prepare(room, out _);
                }
                if (room.MiniItemMode || room.MiniAccelMode)
                    SendMiniSession(Parent, room);
            }
            GrSessionDataPacket(Parent, Parent.Client.Nickname);
            //Thread.Sleep(10);
            GrSlotDataPacket(roomId);

            // 回到房间：如果上一局有未播报的计分结果，这时才发（不在结算界面发）
            RoomScore.OnRoomEntered(roomId, Parent.Client.Nickname);

            // 进房后按建房时选的人数锁掉多余格子（只做一次）
            if (room != null && !room.RoomSizeApplied)
            {
                room.RoomSizeApplied = true;
                ApplyRoomSize(room, room.PendingMaxPlayers > 0 ? room.PendingMaxPlayers : 8);
            }
            return true;
        }
    }
}
