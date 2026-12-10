using KartRider.IO.Packet;
using KartRider.Logging;
using KartRider_PacketName;
using System;

namespace KartRider.Packet
{
    /// <summary>
    /// 处理 <see cref="PacketName.GameDeathMatchRequestAddScorePacket"/>；以下包格式适用于团队死斗（模式 58）。
    /// 团队死斗中，客户端上报自己的坠落及所属阵营；
    /// 服务端广播红队得分、蓝队得分、坠落玩家 ID。得分是对手的累计坠落次数。
    /// </summary>
    internal sealed class GameDeathMatchRequestAddScorePacket : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.GameDeathMatchRequestAddScorePacket;

        protected override bool Handle(SessionGroup session, InPacket iPacket)
        {
            int roomId = RoomManager.TryGetRoomId(session.Client.Nickname);
            var room = RoomManager.GetRoom(roomId);
            if (room == null)
            {
                return true;
            }
            if (!GameModes.IsDeathMatch(room.GameType))
            {
                Log.Debug($"[DeathMatch] 忽略得分请求：房间 {roomId} 模式 {room.GameType} 不是死斗");
                return true;
            }
            Player player = RoomManager.GetPlayer(roomId, session.Client.Nickname);
            if (player == null)
            {
                return true;
            }

            bool teamMode = room.GameType == GameModes.DeathMatchTeam;
            byte reportedTeam = iPacket.Available > 0 ? iPacket.ReadByte() : (byte)0;
            if (teamMode && (reportedTeam != player.Team || reportedTeam is not (1 or 2)))
            {
                Log.Debug($"[DeathMatch] 忽略不匹配的坠落上报：{session.Client.Nickname}，上报阵营={reportedTeam}，玩家阵营={player.Team}");
                return true;
            }

            lock (room.Sync)
            {
                if (!room.Started || room.StartTicks == 0 || room.EndTicks != 0 || room.SettleTriggered)
                {
                    return true;
                }

                int personal = room.AddModeScore(player.ID, 1);
                using var score = new OutPacket("GameDeathMatchSetScorePacket");
                if (teamMode)
                {
                    if (player.Team == 1)
                    {
                        room.DeathMatchBlueScore++;
                    }
                    else
                    {
                        room.DeathMatchRedScore++;
                    }
                    score.WriteInt(room.DeathMatchRedScore);
                    score.WriteInt(room.DeathMatchBlueScore);
                    score.WriteInt(player.ID);
                    Log.Info($"[DeathMatch] 房间 {roomId} {session.Client.Nickname} 坠落（阵营 {player.Team}，个人 {personal}，比分 {room.DeathMatchRedScore}:{room.DeathMatchBlueScore}）");
                }
                else
                {
                    score.WriteInt(room.DeathMatchSequence++);
                    score.WriteInt(Math.Clamp(player.ID, 0, 255));
                    score.WriteInt(personal);
                }
                // 按累加顺序排入发送队列，避免并发上报造成比分倒退。
                MultyPlayer.BroadCast(roomId, score);
            }
            return true;
        }
    }
}
