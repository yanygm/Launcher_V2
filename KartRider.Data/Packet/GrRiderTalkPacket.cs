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
using System.Globalization;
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
    /// <summary>处理 <see cref="PacketName.GrRiderTalkPacket"/> 数据包。</summary>
    internal sealed class GrRiderTalkPacket : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.GrRiderTalkPacket;

        private static void SendHelp(SessionGroup session, int playerId)
        {
            SendPrivateLines(session, playerId,
                "#选图 地图名 / #换图 地图名",
                "#开始游戏 / #结束游戏",
                "#开始计分 / #结束计分",
                "#重置 / #重置计分 / #重赛",
                "个人赛：可填写名次分。",
                "组队：可填总分或胜场，道具仅胜场。",
                "#模式列表：查看房名关键词和生效时机",
                "#星标随机：按开启者的星标换图",
                "#星标随机 刷新 / #星标随机 关闭",
                "比赛内短语：#结束游戏",
                "短语结束游戏：单人结束，多人仅退出自己");
        }

        private static void SendModeList(SessionGroup session, int playerId)
        {
            SendPrivateLines(session, playerId,
                "【仅建房时生效】以下按房名是否包含关键词判断，改名不会切换或取消玩法。",
                "个人竞速 / 组队竞速＋「RP赛」→ 对应的个人 / 组队竞速无限RP赛。",
                "个人道具 / 组队道具＋「RP赛」→ 对应的个人 / 组队道具RP赛。",
                "个人竞速或个人道具＋「混战」→ 个人混战。",
                "组队夺旗＋「个人夺旗」→ 个人夺旗。",
                "组队道具＋「死斗模式」或「*斗模式」→ 团队死斗。",
                "组队道具＋「地板赛」→ 迷你地板赛（仍显示组队道具）。",
                "个人道具＋「加速赛」→ 迷你个人加速赛（仍显示个人道具）。",
                "组队竞速或组队道具＋「双人组队」「雙人組隊」「[2人]」「双人模式」「雙人模式」之一",
                "→ 对应的双人组队竞速或道具，需服务端开启双人组队。普通房名写「RP赛」时优先转为RP赛。",
                "【改名也生效，但不切换房间模式】",
                "「原版」→ 下次开局使用原版车辆参数、不带飞宠；已分配RP车辆时优先用RP车辆。",
                "「无限」或「無限」→ 下次开局使用无限集气设定。",
                "「标准」「慢速/S0」「普通/S1」「快速/S2」「高速/S3」「真无限」→ 下次开局采用对应的国服速度参数。",
                "「新手」「初级」「L3」「L2」「L1」「Pro」→ 下次开局采用国服复古速度；房名另含「韩服」则用韩服复古。",
                "「比赛」→ 后续按玩家发送的非观战槽位数据中，隐藏其他玩家的昵称和装备信息。");
        }

        internal static void SendPrivateLines(SessionGroup session, int playerId, params string[] lines)
        {
            const int MaxMessageWidth = 40;
            foreach (string line in lines)
            {
                int[] elements = StringInfo.ParseCombiningCharacters(line);
                int start = 0;
                int width = 0;
                for (int i = 0; i < elements.Length; i++)
                {
                    int index = elements[i];
                    int next = i + 1 < elements.Length ? elements[i + 1] : line.Length;
                    int characterWidth = next - index == 1 && char.IsAscii(line[index]) ? 1 : 2;
                    if (width + characterWidth > MaxMessageWidth)
                    {
                        SendPrivateLine(session, playerId, line[start..index]);
                        start = index;
                        width = 0;
                    }
                    width += characterWidth;
                }
                if (width > 0) SendPrivateLine(session, playerId, line[start..]);
            }
        }

        private static void SendPrivateLine(SessionGroup session, int playerId, string line)
        {
            using var packet = new OutPacket("GrRiderEchoPacket");
            packet.WriteInt(playerId);
            packet.WriteString(line);
            session.Client.Send(packet);
        }

        /// <summary>
        /// 解析计分参数：支持混排的关键字「总分/總分」「胜场/勝場」和数字。
        /// 数字含义同以前：1~8 个名次分，第 9 个是未完成分。
        /// </summary>
        private static RoomScore.ScoreKind ParseScoreArgs(IEnumerable<string> tokens, List<int> nums, out bool bad)
        {
            var kind = RoomScore.ScoreKind.Default;
            bad = false;
            foreach (string raw in tokens)
            {
                string t = raw.Trim();
                if (t.Length == 0)
                {
                    continue;
                }
                if (t == "总分" || t == "總分")
                {
                    kind = RoomScore.ScoreKind.TotalPoints;
                    continue;
                }
                if (t == "胜场" || t == "勝場")
                {
                    kind = RoomScore.ScoreKind.WinCount;
                    continue;
                }
                if (!int.TryParse(t, out int v) || Math.Abs((long)v) > 999)
                {
                    bad = true;
                    return kind;
                }
                nums.Add(v);
            }
            return kind;
        }

        protected override bool Handle(SessionGroup Parent, InPacket iPacket)
        {
            string value = iPacket.ReadString();
            // IDA: GrRiderTalkPacket = string + int
            if (iPacket.Available >= 4) iPacket.ReadInt();
            int roomId = RoomManager.TryGetRoomId(Parent.Client.Nickname);
            if (roomId == -1)
            {
                return true;
            }
            var room = RoomManager.GetRoom(roomId);
            if (room == null)
            {
                Log.Info($"GetRoom Failed, roomId = {roomId}");
                return true;
            }

            var player = RoomManager.GetPlayer(roomId, Parent.Client.Nickname);
            if (player == null)
            {
                Log.Info($"GetPlayer Failed, roomId = {roomId}, Parent.Client.Nickname = {Parent.Client.Nickname}");
                return true;
            }

            // 带 # 的命令按「命令名 + 空格 + 参数」解析。
            string trimmedValue = value.Trim();
            string cmdBody = trimmedValue.Length > 1 && trimmedValue[0] == '#' ? trimmedValue.Substring(1) : "";
            int cmdSp = cmdBody.IndexOfAny(new[] { ' ', '\u3000', '\t' });
            string cmd = cmdSp >= 0 ? cmdBody.Substring(0, cmdSp) : cmdBody;
            string cmdRest = cmdSp >= 0 ? cmdBody.Substring(cmdSp + 1) : "";

            if (cmd is "帮助" or "幫助")
            {
                if (!room.Started) SendHelp(Parent, player.ID);
                return true;
            }

            if (cmd is "模式列表" or "模式清單" or "模式清单")
            {
                SendModeList(Parent, player.ID);
                return true;
            }

            if (cmd is "星标随机" or "星標隨機")
            {
                string reply = FavoriteRoomTracks.Change(room, player, cmdRest.Trim(), out bool updateSlots);
                if (updateSlots) GrSlotDataPacket(roomId);
                SendPrivateLines(Parent, player.ID, reply);
                return true;
            }

            using (OutPacket outPacket = new OutPacket("GrRiderEchoPacket"))
            {
                outPacket.WriteInt(player.ID);
                outPacket.WriteString(value);
                BroadCast(roomId, outPacket, Parent.Client.Nickname);
            }

            // #重置计分 / #重置：仅计分发起者，清零但保持计分（可带参数换表或换计分方式）
            if (cmd == "重置" || cmd == "重置计分" || cmd == "重置計分")
            {
                var rnums = new List<int>();
                var rkind = ParseScoreArgs(
                    cmdRest.Split(new[] { ' ', '\u3000', '\t' }, StringSplitOptions.RemoveEmptyEntries),
                    rnums, out bool rbad);
                string rmsg;
                if (rbad) rmsg = "参数不对：可写「总分/胜场」，再加最多 9 个整数（8 个名次分 + 未完成分）";
                else RoomScore.Reset(room, player, rnums, rkind, out rmsg);

                using (var pkt = new OutPacket("GrRiderEchoPacket"))
                {
                    pkt.WriteInt(player.ID);
                    pkt.WriteString(rmsg);
                    BroadCast(roomId, pkt);
                }
                return true;
            }

            // #重赛：仅计分发起者，撤销最近一局（不解析任何后缀）
            if (cmd == "重赛" || cmd == "重賽")
            {
                RoomScore.Replay(room, player, out string replayMsg);
                using (var pkt = new OutPacket("GrRiderEchoPacket"))
                {
                    pkt.WriteInt(player.ID);
                    pkt.WriteString(replayMsg);
                    BroadCast(roomId, pkt);
                }
                return true;
            }

            if (cmd == "开始计分" || cmd == "開始計分" || cmd == "结束计分" || cmd == "結束計分")
            {
                string reply;
                if (cmd == "开始计分" || cmd == "開始計分")
                {
                    var nums = new List<int>();
                    var kind = ParseScoreArgs(
                        cmdRest.Split(new[] { ' ', '\u3000', '\t' }, StringSplitOptions.RemoveEmptyEntries),
                        nums, out bool bad);
                    if (bad)
                    {
                        reply = "参数不对：可写「总分/胜场」，再加最多 9 个整数（8 个名次分 + 未完成分）";
                    }
                    else
                    {
                        RoomScore.TryStart(room, player, nums, kind, out string msg);
                        reply = msg;
                    }
                }
                else
                {
                    RoomScore.Stop(roomId, out string msg);
                    reply = msg;
                }

                using (var pkt = new OutPacket("GrRiderEchoPacket"))
                {
                    pkt.WriteInt(player.ID);
                    pkt.WriteString(reply);
                    BroadCast(roomId, pkt);
                }
                return true;
            }

            // 命令名后面没加空格（如 #重置5 3 2 / #开始计分10 8）：提示格式错误，
            // 不再静默忽略，避免玩家以为自己发成功了
            foreach (string known in new[] { "重置计分", "重置計分", "开始计分", "開始計分", "结束计分", "結束計分", "重置", "重赛", "重賽" })
            {
                if (cmd.Length > known.Length && cmd.StartsWith(known, StringComparison.Ordinal))
                {
                    string example =
                        known.StartsWith("重置", StringComparison.Ordinal) ? "#重置 5 3 2" :
                        known.StartsWith("开始", StringComparison.Ordinal) ? "#开始计分 总分" :
                        known.StartsWith("结束", StringComparison.Ordinal) ? "#结束计分" :
                        "#重赛";
                    using var badPkt = new OutPacket("GrRiderEchoPacket");
                    badPkt.WriteInt(player.ID);
                    badPkt.WriteString($"格式错误：命令和参数之间要加空格，例如 {example}");
                    BroadCast(roomId, badPkt);
                    return true;
                }
            }

            if (cmd is "选图" or "换图" or "選圖" or "換圖")
            {
                lock (room.Sync)
                {
                    if (room.FavoriteTracks != null)
                    {
                        SendPrivateLines(Parent, player.ID, FavoriteRoomTracks.ManualTrackLocked);
                        return true;
                    }

                    uint track = RandomTrack.GetHash(cmdRest.Trim());
                    if (track != 0)
                    {
                        room.track = track;
                        room.AiFixedTrack = false;
                        GrSlotDataPacket(roomId);
                    }
                }
                return true;
            }
            else if (cmd is "开始游戏" or "開始遊戲")
            {
                GrSessionDataPacket(Parent);
                return true;
            }
            else if (cmd is "结束游戏" or "結束遊戲")
            {
                StopGame(roomId, Parent);
                return true;
            }
            return true;
        }
    }
}
