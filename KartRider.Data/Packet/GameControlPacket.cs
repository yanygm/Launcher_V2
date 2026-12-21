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
    /// <summary>处理 <see cref="PacketName.GameControlPacket"/> 数据包。</summary>
    internal sealed class GameControlPacket : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.GameControlPacket;

        protected override bool Handle(SessionGroup Parent, InPacket iPacket)
        {
            int roomId = RoomManager.TryGetRoomId(Parent.UserNo);
            var room = RoomManager.GetRoom(roomId);
            if (room == null)
            {
                return true;
            }
            var state = iPacket.ReadInt();
            //start
            if (state == 0 && room.StartTicks == 0)
            {
                // 存档这个客户端的 state=0 原始载荷：官方下发的 state=1 就是把它回声回去
                // （前 4 字节改成 1、再 4 字节写 StartTicks，其余原样），长度/内容各客户端不同。
                byte[] raw = iPacket.GetRawBuffer();
                if (raw != null && raw.Length >= 8)
                {
                    byte[] tpl = new byte[raw.Length];
                    Buffer.BlockCopy(raw, 0, tpl, 0, raw.Length);
                    room.StartControlTemplate[Parent.UserNo] = tpl;
                }
                // 注意：这里必须调 Start() —— 它是「arm 就绪等待 → 4 秒后下发 state=1」的唯一入口。
                // 11-17 00:12 曾在开局包发出后跳过这一步，结果客户端卡在起步线永远等不到 3-2-1。
                Start(Parent, roomId);
            }
            //finish
            else if (state == 2)
            {
                // 抓包：客户端在 state 后额外写了一个保留字节，真正的完赛时间在下一处 uint。
                // 旧实现直接 ReadUInt() 会读到 time<<8，结算显示的用时/名次全部偏移。
                var time = ReadFinishTime(iPacket);
                var player = RoomManager.GetPlayer(roomId, Parent.UserNo);
                if (GameModes.IsChallenger(room.GameType))
                {
                    if (player != null)
                    {
                        MultyPlayer.RecordCampaignFinish(room, player.ID, time);
                    }
                    return true;
                }
                int settleEpoch;
                lock (room.Sync)
                {
                    if (!room.Started || room.StartTicks == 0 || room.SettleTriggered) return true;
                    if (player != null)
                    {
                        using var oPacket = new OutPacket("GameRaceTimePacket");
                        oPacket.WriteInt(player.ID);
                        oPacket.WriteUInt(time);
                        BroadCast(roomId, oPacket);
                        room.TimeData.TryAdd(player.ID, time);
                        Log.Info($"GameControlPacket, ID = {player.ID}, Time = {time}");
                    }
                    bool scoreMode = GameModes.IsScoreMode(room.GameType);
                    if (room.EndTicks == 0)
                    {
                        // 夺旗赛/死斗按服务端计时结算，提前上报不能启动结算。
                        if (scoreMode)
                        {
                            Log.Debug($"[Mode] 房间 {roomId} 积分制比赛忽略提前完赛上报（{time}ms）");
                            return true;
                        }
                        if (player == null) return true;
                        room.SnapshotMembers = DeepCopyMembers(room._IDs);
                        room.EndTicks = ConvertTick() + 10000;
                        using var oPacket = new OutPacket("GameControlPacket");
                        oPacket.WriteInt(3);
                        oPacket.WriteUInt(room.EndTicks);
                        BroadCast(roomId, oPacket, Parent.Client.Nickname);
                        Set_settleTrigger(room);
                        return true;
                    }
                    if (!scoreMode) return true;
                    settleEpoch = room.RaceEpoch;
                }
                // 积分制比赛在服务端发 state=3 后收到客户端回报，立即结算。
                SettleRoom(room, settleEpoch);
            }
            return true;
        }

        /// <summary>
        /// 读取 GameControlPacket(state=2) 的完赛时间。
        ///
        /// 历史：老版本客户端在 state 后多写了一个保留字节，所以这里曾有
        /// 「第一个字节是 0 就从下一个字节读」的兼容分支。但用时是小端 uint32，
        /// 第一个字节就是**最低字节**：用时恰好是 256 的整数倍时（约 1/256 的概率）
        /// 会把正常数据误判成「带保留字节」，读出来的值被除以 256。
        /// 例：110080ms(0x0001AE00) 被读成 430ms，结算界面显示成 0:00.43。
        ///
        /// 现在改为：先按正常 4 字节读，只有读出来明显不合理时才回退到旧布局。
        /// </summary>
        static uint ReadFinishTime(InPacket iPacket)
        {
            byte[] raw = iPacket.GetRawBuffer();
            int pos = iPacket.Position;
            if (raw == null || pos < 0 || raw.Length < pos + 4)
            {
                return iPacket.ReadUInt();
            }

            uint direct = BitConverter.ToUInt32(raw, pos);
            if (GameModes.IsValidFinishTime(direct))
            {
                iPacket.Skip(4);
                return direct;
            }

            // 正常读法不合理 → 可能是旧布局（多一个保留字节）
            if (raw.Length >= pos + 5)
            {
                uint shifted = BitConverter.ToUInt32(raw, pos + 1);
                if (GameModes.IsValidFinishTime(shifted))
                {
                    iPacket.Skip(5);
                    return shifted;
                }
            }

            return iPacket.ReadUInt();
        }
    }
}
