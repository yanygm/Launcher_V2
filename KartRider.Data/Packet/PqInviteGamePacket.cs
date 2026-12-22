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
    /// <summary>处理 <see cref="PacketName.PqInviteGamePacket"/> 数据包。</summary>
    internal sealed class PqInviteGamePacket : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqInviteGamePacket;

        protected override bool Handle(SessionGroup Parent, InPacket iPacket)
        {
            uint UserID = iPacket.ReadUInt();
            string nickname = ClientManager.GetNickname(UserID);
            if (string.IsNullOrEmpty(nickname))
            {
                return true; // 无效用户
            }

            // 被邀请者已在房间中，不接受邀请
            int targetRoomId = RoomManager.TryGetRoomId(nickname);
            if (targetRoomId != -1)
            {
                return true;
            }

            var parent = ClientManager.GetParent(nickname);
            if (parent != null)
            {
                // 先登记服务端邀请资格，再原样转发邀请包。只有仍在同一房间、同一会话中的
                // 邀请人才能签发；目标登录该账号并进入该房间实例时才能使用，成功入座后消费。
                if (Parent.UserNo != 0 && parent.UserNo != 0 && Parent.UserNo != parent.UserNo)
                {
                    int inviterRoomId = RoomManager.TryGetRoomId(Parent.UserNo);
                    GameRoom room = RoomManager.GetRoom(inviterRoomId);
                    bool granted = false;
                    if (room != null)
                    {
                        // 与开局/销毁时的撤销使用同一把房间锁，避免刚撤销又登记出一条过期邀请。
                        lock (room.Sync)
                        {
                            granted = !room.Started && ReferenceEquals(RoomManager.GetRoom(room.RoomId), room)
                                && room.TryFindPlayer(Parent.UserNo, out _, out _, Parent)
                                && RoomInvitationStore.Grant(Parent.UserNo, parent.UserNo,
                                    room.RoomId, room, Environment.TickCount64);
                        }
                    }
                    if (granted)
                    {
                        Log.Debug($"[Invite] {Parent.Client.Nickname} 邀请 {nickname} 进入房间 {room.RoomId}，"
                                  + $"资格 {RoomInvitationStore.LifetimeMs / 1000} 秒内有效");
                    }
                }

                using (OutPacket outPacket = new OutPacket("PrInviteGamePacket"))
                {
                    outPacket.WriteBytes(iPacket.ReadBytes(iPacket.Available));
                    parent.Client.Send(outPacket);
                }
            }
            return true;
        }
    }
}
