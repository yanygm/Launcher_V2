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
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Windows.Forms.Design;
using System.Xml;
using System.Xml.Linq;

namespace KartRider.Packet
{
    /// <summary>处理 <see cref="PacketName.PqFinishTimeAttack"/> 数据包。</summary>
    internal sealed class PqFinishTimeAttack : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqFinishTimeAttack;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            int type = inPacket.ReadInt();
            inPacket.ReadInt();
            byte RewardType = inPacket.ReadByte();
            inPacket.ReadInt();
            inPacket.ReadInt();
            inPacket.ReadInt(); //使用加速器次数
            inPacket.ReadInt(); //碰撞次数
            var finishConfig = ProfileService.GetProfileConfig(session.Client.Nickname);
            finishConfig.Rider.Time = inPacket.ReadUInt();
            uint playedTrack = session.QuestTimeAttackTrack;
            session.QuestTimeAttackTrack = 0;
            bool validFinish = GameModes.IsValidFinishTime(finishConfig.Rider.Time);
            if (session.CompetitiveAttempt is { Time: 0 } competitive)
            {
                if (RewardType <= 1 && validFinish)
                    competitive.Time = finishConfig.Rider.Time;
                else
                    session.CompetitiveAttempt = null;
            }
            if (playedTrack != 0 && RewardType <= 1 && validFinish)
                QuestProgress.RecordTimeAttack(session, playedTrack);
            byte? duelLevel = null;
            var duel = session.TimeAttackDuel;
            if (duel != null)
            {
                session.TimeAttackDuel = null;
                if (RewardType == 1 && validFinish)
                {
                    duelLevel = QuestProgress.CompleteDuel(session.UserNo, duel, DateTime.Now);
                    if (duelLevel == null) session.TimeAttackDuel = duel; // 存盘失败，可重试同一关
                }
            }
            var finishReward = TimeReward.FinishReward(RewardType);
            finishConfig.Rider.RP += finishReward.RP;
            finishConfig.Rider.Lucci += finishReward.Lucci;
            ProfileService.Save(session.Client.Nickname, finishConfig);
            var timeSpan = TrackRankData.GetTimeSpan(finishConfig.Rider.Time);
            Log.Info($"FinishTimeAttack: {RewardType} / {RandomTrack.GetTrackName(finishConfig.Rider.Track)} / {timeSpan.min}:{timeSpan.sec}:{timeSpan.mil}");
            using (OutPacket outPacket = new OutPacket("PrFinishTimeAttack"))
            {
                outPacket.WriteInt(type);
                if (duelLevel is > 0)
                {
                    outPacket.WriteInt(0);
                    outPacket.WriteInt(0);
                    outPacket.WriteByte(0); //完成赛道
                    outPacket.WriteByte(0); //使用加速器道具（完成时累积）
                    outPacket.WriteByte(0); //撞击次数%s次以内
                    outPacket.WriteByte(0); //达成赛道纪录
                    outPacket.WriteInt(duel.MissionSetIndex);
                    TimeAttack.WriteDuelProgress(outPacket, duelLevel.Value);
                }
                else
                {
                    outPacket.WriteHexString("00 00 00 00 00 00 00 00 00 00 00 00 FF FF FF FF 00 00 00 00 00");
                }
                if (RewardType == 0)
                {
                    outPacket.WriteUInt(10);
                    outPacket.WriteUInt(20);
                }
                else if (RewardType == 1)
                {
                    outPacket.WriteUInt(20);
                    outPacket.WriteUInt(50);
                }
                session.Client.Send(outPacket);
            }
            CompetitiveRanking.Submit(session);
            TrackRankData.AddTrackRank(finishConfig.Rider.Track, finishConfig.Rider.SpeedType, finishConfig.Rider.GameType, new TrackRank
            {
                UserNO = session.UserNo,
                Nickname = session.Client.Nickname,
                Kart = ProfileService.GetProfileConfig(session.Client.Nickname).RiderItem.Set_Kart,
                Time = finishConfig.Rider.Time
            });
            return true;
        }
    }
}
