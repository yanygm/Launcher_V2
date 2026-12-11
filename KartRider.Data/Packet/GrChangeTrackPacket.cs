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
    /// <summary>处理 <see cref="PacketName.GrChangeTrackPacket"/> 数据包。</summary>
    internal sealed class GrChangeTrackPacket : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.GrChangeTrackPacket;

        protected override bool Handle(SessionGroup Parent, InPacket iPacket)
        {
            int roomId = RoomManager.TryGetRoomId(Parent.Client.Nickname);
            var room = RoomManager.GetRoom(roomId);
            if (room == null)
            {
                return true;
            }
            uint newTrack = iPacket.ReadUInt();
            string requiredTrackType = GameModes.TrackGameType(room.GameType);
            if (requiredTrackType != null
                && RandomTrack.TrackList.ContainsKey(newTrack)
                && !RandomTrack.IsTrackOfGameType(newTrack, requiredTrackType))
            {
                // 夺旗/死斗只能选对应类型的地图，选普通图会让客户端进图闪退
                Log.Warn($"[Room] 房间 {roomId} 模式 {GameModes.Name(room.GameType)} 拒绝地图 {RandomTrack.GetTrackName(newTrack)}（需要 {requiredTrackType} 类型）");
                GrSlotDataPacket(roomId);
                return true;
            }
            lock (room.Sync)
            {
                if (room.FavoriteTracks != null)
                {
                    if (RoomManager.GetPlayer(roomId, Parent.Client.Nickname) is Player player)
                        GrRiderTalkPacket.SendPrivateLines(Parent, player.ID, FavoriteRoomTracks.ManualTrackLocked);
                    GrSlotDataPacket(roomId);
                    return true;
                }

                // 随机选项清掉固定图；选择具体地图则在开局沿用该图。
                room.track = newTrack;
                room.AiFixedTrack = newTrack > 40;
                room.trackTemp = room.AiFixedTrack ? newTrack : 0;
                if (room.AiFixedTrack && room.GetAiCount() > 0 &&
                    RandomTrack.TrackList.TryGetValue(newTrack, out var chosen) && !chosen.basicAi)
                {
                    Log.Warn($"[Room] 房间 {roomId} 换到没有 AI 导航数据的图 {RandomTrack.GetTrackName(newTrack)}，AI 可能不会跑");
                }
            }
            // IDA: GrChangeTrackPacket = int + int
            if (iPacket.Available >= 4) iPacket.ReadInt();
            Log.Info($"[Room] 房间 {roomId} 换图：{RandomTrack.GetTrackName(room.track)}（AI 房固定图={room.AiFixedTrack}）");
            GrSlotDataPacket(roomId);
            return true;
        }
    }
}
