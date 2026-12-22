using ExcData;
using KartRider.Common.Network;
using KartRider.Common.Utilities;
using KartRider.IO.Packet;
using KartRider.Logging;
using KartRider.Packet;
using KartRider_PacketName;
using Profile;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using System.Xml;
using System.Xml.Linq;
using System.Security;
using System.Data.Common;
using System.Windows.Forms;

namespace KartRider;

public static class MultyPlayer
{
    public static Dictionary<short, AICharacter> aiCharacterDict = new Dictionary<short, AICharacter>();
    public static Dictionary<short, AIKart> aiKartDict = new Dictionary<short, AIKart>();
    public static readonly ConcurrentDictionary<uint, byte> StartTimeAttack = new();
    public static int[] teamPoints = { 10, 8, 6, 5, 4, 3, 2, 1 };

    /// <summary>双人组队专用名次分（第 3 名 6→7）。普通组队/个人仍用 teamPoints。</summary>
    public static int[] duoTeamPoints = { 10, 8, 7, 5, 4, 3, 2, 1 };

    /// <summary>按房间模式取名次分；名次超出表长返回 0（避免满员+AI 时越界）。</summary>
    static int RankPoint(GameRoom room, int rank)
    {
        int[] table = room != null && room.DuoTeam ? duoTeamPoints : teamPoints;
        return rank >= 0 && rank < table.Length ? table[rank] : 0;
    }

    // 记录正在等待全员就绪的房间，防止同一房间重复启动检测定时器（多个玩家可能同时触发 Start）
    private static readonly ConcurrentDictionary<GameRoom, byte> _readyCheckRooms = new ConcurrentDictionary<GameRoom, byte>();

    public static IPEndPoint GetServerEndPoint(SessionGroup Parent)
    {
        IPEndPoint serverEndPoint = Parent.Client.Socket.LocalEndPoint as IPEndPoint;
        IPAddress clientEndPoint = ((IPEndPoint)Parent.Client.Socket.RemoteEndPoint).Address;

        // ServerIP 由 RouterListener.Start() 后台异步填充；
        // 若尚未填充完成则走下方回退分支（配置 IP），绝不在通讯路径上同步等待网络请求
        bool isLocalIP;
        lock (RouterListener.RouterIPList)
        {
            isLocalIP = RouterListener.RouterIPList.Contains(clientEndPoint.ToString());
        }
        if (isLocalIP || LanIpGetter.IsInLocalSubnet(clientEndPoint.ToString()))
        {
            return serverEndPoint;
        }
        else if (!string.IsNullOrEmpty(RouterListener.ServerIP))
        {
            int serverPort = ProfileService.SettingConfig.ServerPort;
            return new IPEndPoint(IPAddress.Parse(RouterListener.ServerIP), serverPort);
        }
        else
        {
            string serverIP = LanIpGetter.IsIPv6(ProfileService.SettingConfig.ServerIP) ? "127.0.0.1" : ProfileService.SettingConfig.ServerIP;
            int serverPort = ProfileService.SettingConfig.ServerPort;
            return new IPEndPoint(IPAddress.Parse(serverIP), serverPort);
        }
    }

    public static uint ConvertTick()
    {
        // 1. 先处理负数（TickCount64理论上不会为负，但做防御性判断）
        if (Environment.TickCount64 < 0)
        {
            return 0; // 或根据需求返回uint.MaxValue，TickCount64实际不会为负
        }

        // 2. 判断是否超出uint范围（uint.MaxValue是4294967295）
        if (Environment.TickCount64 > uint.MaxValue)
        {
            return (uint)(Environment.TickCount64 % uint.MaxValue); // 溢出时返回余数
        }

        // 3. 未溢出则直接转换
        return (uint)Environment.TickCount64;
    }

    public static Dictionary<int, int> GetAllRanks(Dictionary<int, uint> timeData)
    {
        if (timeData.Count == 0)
            return new Dictionary<int, int>();

        // 按值降序排序（值越大排名越靠前）
        var sortedItems = timeData
            .OrderBy(item => item.Value)
            .ToList();

        var ranks = new Dictionary<int, int>();

        // 排名从0开始，逐个分配（相同值也会依次+1）
        for (int i = 0; i < sortedItems.Count; i++)
        {
            ranks[sortedItems[i].Key] = i; // 直接使用索引作为排名
        }

        return ranks;
    }

    internal static void Start(SessionGroup Parent, int roomId)
    {
        var room = RoomManager.GetRoom(roomId);
        if (room == null)
        {
            Log.Info($"房间 {roomId} 不存在");
            return;
        }

        // 全员准备校验：没准备齐就绝不进等待流程（必须在 arm 之前判定，否则失败后无法重试）
        // 挑战赛续局（客户端在结算画面点「继续」）时玩家不可能点准备，走豁免。
        if (!room.CampaignContinue && !EnsureAllPlayersReady(room, Parent, "GameControl/Start"))
        {
            return;
        }

        // 每个房间每局只 arm 一次：多名玩家同时点开始 / 各发一次 GameControlPacket 时，
        // 避免重复创建定时器、重复清 Ready（后者会让先到的就绪信号丢失）。
        if (Interlocked.CompareExchange(ref room.StartArmed, 1, 0) != 0)
        {
            Log.Debug($"[Start] 房间 {roomId} 已在等待开局，忽略重复触发");
            return;
        }

        room.Ready.Clear();
        foreach (var player in room._slots)
        {
            if (player is Player p && !string.IsNullOrEmpty(p.Nickname))
            {
                room.Ready[p.UserNo] = false;
            }
        }
        foreach (var player in room.ObIDs)
        {
            if (player is Player p && !string.IsNullOrEmpty(p.Nickname))
            {
                room.Ready[p.UserNo] = false;
            }
        }

        // 全员「准备」已在校验里通过；接下来等各客户端在开赛包后发回任意包（TCP/UDP）即可开局。
        Log.Info($"[Start] 房间 {roomId} 全员已准备，进入开局等待");
        Set_startTrigger(Parent, room);
    }

    // 检查房间内所有存活玩家是否已就绪；假死玩家（TCP/UDP 双通道近期无活动）未就绪不阻塞开始
    static bool IsAllReady(GameRoom room)
    {
        try
        {
            foreach (KeyValuePair<uint, bool> kv in room.Ready)
            {
                // 假死玩家未就绪不影响其他玩家，直接跳过
                if (!kv.Value && HeartbeatMonitor.IsPlayerAlive(kv.Key))
                {
                    return false;
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            // 玩家就绪包并发更新字典导致遍历异常时，返回 false 让下一轮重试
            Log.Info($"就绪状态检查异常: {ex.Message}");
            return false;
        }
    }

    /// <summary>未满足开局条件时回给客户端的拒绝码（与旧版 GrSessionDataPacket 的门槛一致）。</summary>
    private const int DenyStartDenied = 2;

    /// <summary>
    /// 开局校验（对齐旧版 Launcher_P3563 的 GrSessionDataPacket 门槛）：
    /// 房间内每个真人必须是「已准备」（PlayerType = 3），房主除外；观战位与 AI 不参与。
    /// 任何非 3 的状态（含 2 房主值 / 5 未准备 / 客户端没上报的状态）都算没准备——
    /// 旧版就是"不等于 3 即拦"，只在明确等于 5 时拦会漏掉大多数客户端真实上报值。
    /// 返回 false 时已经给请求方回了拒绝包，调用方必须直接 return，不能再往下走开局流程。
    /// </summary>
    internal static bool EnsureAllPlayersReady(GameRoom room, SessionGroup Parent, string path)
    {
        if (room == null)
        {
            return false;
        }

        int readyCount = 0;
        List<string> notReady = new List<string>();
        foreach (RoomMember member in room._IDs)
        {
            if (member is not Player p || string.IsNullOrEmpty(p.Nickname))
            {
                continue;
            }
            // 房主自己不需要准备
            if (p.ID == room.RoomMaster || p.PlayerType == GameRoom.PlayerTypeReady)
            {
                readyCount++;
                continue;
            }
            // 连接已断的槽位不阻塞开局（由心跳/一致性巡检清理，避免整房被幽灵卡死）
            if (p.Session?.Client == null || p.Session.Client.mDisconnected != 0)
            {
                readyCount++;
                continue;
            }
            notReady.Add($"{p.Nickname}(state={p.PlayerType})");
        }

        int playerCount = room.GetPlayerCount();
        if (playerCount < 1 || readyCount >= playerCount)
        {
            return true;
        }

        Log.Info($"[Start] 房间 {room.RoomId} 拒绝开局（{path}）：未准备 {string.Join(", ", notReady)}，ready={readyCount}/{playerCount}");
        if (Parent?.Client != null)
        {
            using (OutPacket deny = new OutPacket("GrReplyStartPacket"))
            {
                deny.WriteInt(DenyStartDenied);
                Parent.Client.Send(deny);
            }
        }
        return false;
    }

    /// <summary>
    /// 开局调度：从「发出 GrCommandStartPacket」那一刻开始计时。
    ///
    /// 判定（只统计 UDP 心跳）：每人累计 2 次 PqUdpEcho 即通过。
    ///   · 满 4000ms 且全员通过  → 立刻下发 state=1
    ///   · 到 15000ms 仍未通过  → 把不通过的玩家按掉线移出房间，剩下的人开局
    /// </summary>
    static void Set_startTrigger(SessionGroup Parent, GameRoom room)
    {
        const int GraceMs = 4000;      // 客户端就绪 → state=1 的最小缓冲（起步动画过渡需要时间）
        const int KickAtMs = 15000;    // 兜底：此时删人并开局

        long fallback = Environment.TickCount64;
        // 缓冲从「客户端就绪（state=0）」这一刻起算：地图加载再久也保证有完整前置等待
        long startTicks = fallback;

        // 通过判定：开赛包之后收到过任意一个包就通过（TCP 或 UDP 都算，由 MarkPlayerPacket 统一置位）。
        // 实测官服每局都有 GameControlPacket(state=0) 这一个 TCP 包，UDP 也会有若干；
        // 但把门槛设成「UDP 两次」会让开局经常被拖到 10~15 秒（39312 P2P 端口几乎没流量）。
        bool IsReady(uint userNo, out string why)
        {
            bool seen = room.Ready.TryGetValue(userNo, out bool v) && v;
            why = seen ? "OK" : "无包";
            return seen;
        }

        var timer = new System.Timers.Timer();
        timer.Interval = 100;
        timer.AutoReset = true;
        long lastLog = 0;

        void Finish(string reason)
        {
            try
            {
                timer.Stop();
                timer.Dispose();
            }
            catch
            {
            }
            Log.Info($"[Start] 房间 {room.RoomId} 开局（{reason}，就绪后 {Environment.TickCount64 - startTicks}ms）");
            startTrigger(Parent, room, null, null);
        }

        timer.Elapsed += (s, e) =>
        {
            try
            {
                if (RoomManager.GetRoom(room.RoomId) != room)
                {
                    timer.Stop();
                    timer.Dispose();
                    return;
                }

                long elapsed = Environment.TickCount64 - startTicks;
                var racers = room._slots.OfType<Player>()
                    .Where(p => p.UserNo != 0)
                    .ToList();

                if (racers.Count == 0)
                {
                    timer.Stop();
                    timer.Dispose();
                    room.ReadinessCollect = false;
                    room.Started = false;
                    room.StartedPlayerCount = 0;
                    Log.Warn($"[Start] 房间 {room.RoomId} 已无真人，取消开局");
                    RoomManager.RemoveRoom(room);
                    return;
                }

                bool allReady = racers.All(player => IsReady(player.UserNo, out _));

                // ① 缓冲到点，且全员 TCP/UDP 至少有一个包
                if (elapsed >= GraceMs && allReady)
                {
                    Finish($"{GraceMs / 1000} 秒到点，{racers.Count} 人 TCP/UDP 全部通过");
                    return;
                }

                // ② 15 秒兜底：删人不通过的，剩下的人开局
                if (elapsed >= KickAtMs)
                {
                    int kicked = KickStartFailed(room);
                    if (room.GetPlayerCount() == 0)
                    {
                        timer.Stop();
                        timer.Dispose();
                        room.ReadinessCollect = false;
                        room.Started = false;
                        room.StartedPlayerCount = 0;
                        Log.Warn($"[Start] 房间 {room.RoomId} 兜底后已无真人，取消开局");
                        RoomManager.RemoveRoom(room);
                        return;
                    }
                    Finish($"兜底 {KickAtMs}ms，剔除 {kicked} 人后开局");
                    return;
                }

                // 每秒输出一次等待进度（谁还没就绪、为什么），方便排查"卡在起步界面"
                if (elapsed - lastLog >= 1000)
                {
                    lastLog = elapsed;
                    var parts = new List<string>();
                    foreach (Player player in racers)
                    {
                        IsReady(player.UserNo, out string w);
                        parts.Add(player.Nickname + "(" + w + ")");
                    }
                    Log.Info($"[Start] 房间 {room.RoomId} 等待开局 {elapsed}ms  " + string.Join(" ", parts));
                }
            }
            catch (Exception ex)
            {
                Log.Warn("[Start] 开局调度异常，直接开局", ex);
                Finish("异常兜底");
            }
        };

        timer.Start();
    }

    /// <summary>
    /// 开局兜底：把「TCP 没动静 / UDP 心跳不足 3 次」的玩家按掉线移出房间，并处理房主转移。
    /// 返回被移出的人数。
    /// </summary>
    static int KickStartFailed(GameRoom room)
    {
        var kicked = new List<string>();
        foreach (RoomMember member in room._slots.ToArray())
        {
            if (!(member is Player p) || string.IsNullOrEmpty(p.Nickname))
            {
                continue;
            }
            string nick = p.Nickname;
            bool seen = room.Ready.TryGetValue(p.UserNo, out bool v) && v;
            if (seen)
            {
                continue;   // 已通过，不动
            }

            int slotId = RoomManager.GetPlayerSlotId(room.RoomId, p.UserNo);
            if (slotId == -1)
            {
                room.Ready.TryRemove(p.UserNo, out _);
                room.Heartbeat.TryRemove(p.UserNo, out _);
                continue;
            }

            Log.Warn($"[Start] 房间 {room.RoomId} 玩家 {nick} 开局检测未通过（15 秒内 TCP/UDP 都没有包），移出房间并断开");
            try
            {
                RoomManager.RemovePlayer(room.RoomId, (byte)slotId, p.UserNo, p.Session);
                // 只从房间移除而不通知，客户端会永远停在起步界面等 state=1
                // 直接断开连接，让客户端回到登录界面。
                SessionGroup sg = ClientManager.GetParent(p.UserNo);

                // 让客户端回到自己小屋
                if (sg != null && sg.Client != null)
                {
                    MyRoomData.ChRpEnterMyRoomPacket(sg, nick);
                }
                else
                {
                    sg?.Client?.Disconnect();
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"[Start] 移出 {nick} 失败：{ex.Message}");
            }
            room.Ready.TryRemove(p.UserNo, out _);
            room.Heartbeat.TryRemove(p.UserNo, out _);
            kicked.Add(nick);
        }

        // 房主被移出时，把房主转给剩余玩家中 slot 最小者
        bool masterAlive = room._slots.Any(m => m is Player mp && mp.ID == room.RoomMaster);
        if (!masterAlive && room.GetPlayerCount() > 0)
        {
            Player next = room._slots.OfType<Player>().OrderBy(pp => pp.ID).FirstOrDefault();
            if (next != null)
            {
                room.RoomMaster = next.ID;
                next.PlayerType = GameRoom.PlayerTypeRoomMaster;
                Log.Info($"[Start] 房主已转移给 {next.Nickname}");
            }
        }

        return kicked.Count;
    }

    static void startTrigger(SessionGroup Parent, GameRoom room, object sender, System.Timers.ElapsedEventArgs e)
    {
        lock (room.Sync)
        {
            if (room.StartTicks != 0)
            {
                Log.Info($"startTrigger: room.StartTicks 已经设置,跳过执行");
                return;
            }
            room.StartTicks = ConvertTick() + 3000;
            room.FavoriteTracks?.MarkPlayed(room.trackTemp);
        }
        room.TimeData.Clear();
        room.Ranking.Clear();
        room.EndTicks = 0;
        room.SettleTriggered = false;
        room.TeamGauge.Clear();
        room.Ready.Clear();
        room.CampaignContinue = false;   // 续局豁免到此为止，下一局恢复正常校验
        // 对局代际 +1：本局之前挂着的到期定时器/结算定时器全部作废
        int raceEpoch = Interlocked.Increment(ref room.RaceEpoch);
        room.ResetModeScores();

        // 挑战者模式由指定的 AI 主机模拟 AI（抓包值 = 房内最后的真人 ID）；
        // 其余模式保持原来的 0。
        int aiMaster = 0;
        if (GameModes.IsChallenger(room.GameType))
        {
            foreach (RoomMember member in room._slots)
            {
                if (member is Player p && p.ID > aiMaster)
                {
                    aiMaster = p.ID;
                }
            }
        }
        using (OutPacket oPacket = new OutPacket("GameAiMasterSlotNoticePacket"))
        {
            oPacket.WriteInt(aiMaster);
            BroadCast(room.RoomId, oPacket);
            // AI 定位已完成（AI 会动了），这里降级为 Debug 留痕
            if (GameModes.IsChallenger(room.GameType))
            {
                var ids = new List<string>();
                foreach (RoomMember m in room._slots)
                {
                    if (m is Player cp && !string.IsNullOrEmpty(cp.Nickname))
                    {
                        ids.Add($"{cp.Nickname}#id{cp.ID}/slot{cp.SlotId}");
                    }
                }
                Log.Debug($"[挑战赛] AI 主机下发 id={aiMaster}；房内真人 {string.Join(", ", ids)}");
            }
        }
        // state=1：先全部构造好，再一口气发出去，尽量保证所有客户端在同一时刻收到
        room.ReadinessCollect = false;
        var startTargets = new List<(Player Player, OutPacket Packet)>();
        foreach (RoomMember member in room._slots)
        {
            if (member is Player sp && !string.IsNullOrEmpty(sp.Nickname))
            {
                startTargets.Add((sp, BuildStartControl(room, sp)));
            }
        }
        // 观战位同样要下发 state=1：它是倒计时（3-2-1）和比赛时间基准的触发包。
        // 之前只遍历 _slots，观战者收不到 → 没有倒数、车辆走位一抖一抖。
        foreach (RoomMember member in room.ObIDs)
        {
            if (member is Player op && !string.IsNullOrEmpty(op.Nickname))
            {
                startTargets.Add((op, BuildStartControl(room, op)));
            }
        }
        foreach (var (target, packet) in startTargets)
        {
            try
            {
                target.Session.Client.Send(packet);
            }
            catch (Exception ex)
            {
                Log.Warn($"[Start] 下发 state=1 失败 {target.Nickname}: {ex.Message}");
            }
        }
        foreach (var (_, packet) in startTargets)
        {
            try { packet.Dispose(); } catch { }
        }

        // 夺旗赛：抓包中服务端在开局后立即下发 0:0 初始化比分板
        if (GameModes.IsTeamFlagMode(room.GameType))
        {
            BroadcastFlagScore(room);
        }
        ArmModeDeadline(room, raceEpoch);
    }

    /// <summary>
    /// 下发 GameControlPacket(state)（默认 state=1）。
    /// 官方抓包里这个包是「把该客户端自己发的 state=0 载荷回声回来」：
    /// 前 4 字节改成目标 state、再 4 字节写 tick，其余（槽位/名次等）原样保留。
    /// 拿不到模板时退回极简包（只有 state + ticks），客户端也能跑。
    /// state=4 也用同一条路：官服挑战赛每局结算后紧跟一个 88 字节的 per-client GameControl，
    /// 客户端据此进「本局结算」画面，之后才会发 GrRequestStartPacket 申请下一局。
    /// </summary>
    static OutPacket BuildStartControl(GameRoom room, Player p, uint state = 1, uint? tick = null)
    {
        uint useTick = tick ?? (state == 1 ? room.StartTicks : ConvertTick());
        OutPacket oPacket = new OutPacket("GameControlPacket");

        // 挑战赛的 state=3 / state=4：官方是固定结构（客户端反编译读法见 CampaignControlPayloads 注释）。
        // ⚠ 2026-11-17 修正：官服那局是 **3 真人 + 3 AI**，那份负载里的槽位表也是按 6 个格子填的，
        // 直接硬编码到 1 人房可能反而不对。先用 false（退回「拿该客户端 state=0 模板改 state/tick」）。
        const bool UseOfficialControlPayload = false;
        if (UseOfficialControlPayload && GameModes.IsChallenger(room.GameType))
        {
            byte[] official = CampaignControlPayloads.Build(state, useTick);
            if (official != null)
            {
                oPacket.WriteBytes(official);
                return oPacket;
            }
        }

        if (room.StartControlTemplate.TryGetValue(p.UserNo, out byte[] tpl) && tpl != null && tpl.Length >= 8)
        {
            byte[] echo = new byte[tpl.Length];
            Buffer.BlockCopy(tpl, 0, echo, 0, tpl.Length);
            BitConverter.GetBytes(state).CopyTo(echo, 0);
            BitConverter.GetBytes(useTick).CopyTo(echo, 4);
            oPacket.WriteBytes(echo);
        }
        else
        {
            oPacket.WriteInt((int)state);
            oPacket.WriteUInt(useTick);
        }
        return oPacket;
    }

    /// <summary>
    /// 挑战赛：按官服抓包形状，给每个客户端单独发一份 GameControlPacket（state=3 / state=4）。
    ///
    /// 抓包证据（`_work/官服挑战赛抓包全解析.md` 6.2）：官服 state=3 与 state=4 都是 **84 字节**，
    /// 两者**逐字节只差 `[4..7]`=state 和 `[8..11]`=tick**，其余 76 字节完全相同 ——
    /// 也就是「每人一份的固定负载」，不是 8 字节最小包。我做的是拿该客户端自己 state=0 的模板
    /// 改 state/tick 再发回去（模板里就是它自己的槽位/名次数据）。
    /// </summary>
    internal static void SendControlEcho(GameRoom room, uint state, uint tick, string excludeNickname = null)
    {
        if (room == null)
        {
            return;
        }
        int sent = 0;
        foreach (RoomMember member in room._IDs)
        {
            if (member is not Player p || string.IsNullOrEmpty(p.Nickname))
            {
                continue;
            }
            if (!string.IsNullOrEmpty(excludeNickname) && p.Nickname == excludeNickname)
            {
                continue;   // 官服：state=3 不回给刚冲线的那个人
            }
            if (p.Session?.Client == null)
            {
                continue;
            }
            try
            {
                using (OutPacket oPacket = BuildStartControl(room, p, state, tick))
                {
                    if (!p.Session.Client.IsAlive)
                    {
                        // Send() 对已断开的会话是静默丢包，不检查就会出现「已发 1 人」但其实一个字节都没出去的假日志。
                        Log.Warn($"[挑战赛] 房间 {room.RoomId} 会话已断开，GameControl(state={state}) 无法送达 {p.Nickname}");
                        continue;
                    }
                    int len = oPacket.Length;
                    p.Session.Client.Send(oPacket);
                    sent++;
                    Log.Debug($"[挑战赛] GameControl(state={state}) → {p.Nickname}，{len} 字节");
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"[挑战赛] 房间 {room.RoomId} 下发 GameControl(state={state}) 失败 {p.Nickname}: {ex.Message}");
            }
        }
        Log.Info($"[挑战赛] GameControl(state={state}) 回声已发 {sent} 人（房间 {room.RoomId}）");
    }

    /// <summary>
    /// 对局中有人掉线时广播。官方抓包实测：玩家 UDP 停发约 6.6 秒后，
    /// 服务端下发 12 字节的 GameUserLeaveNoticePacket：[包ID][playerId][0]，
    /// 其余玩家客户端据此弹出"XXX 掉线了"。
    /// </summary>
    public static void GameUserLeaveNoticePacket(GameRoom room, int playerId)
    {
        if (room == null)
        {
            return;
        }
        using (OutPacket oPacket = new OutPacket("GameUserLeaveNoticePacket"))
        {
            oPacket.WriteInt(playerId);
            oPacket.WriteInt(0);
            BroadCast(room.RoomId, oPacket);
        }

    }

    /// <summary>夺旗赛比分广播（GameFlagSetScorePacket：红队夺旗数、蓝队夺旗数）。</summary>
    internal static void BroadcastFlagScore(GameRoom room)
    {
        using (OutPacket oPacket = new OutPacket("GameFlagSetScorePacket"))
        {
            oPacket.WriteUInt((uint)Math.Max(0, room.RedFlagScore));
            oPacket.WriteUInt((uint)Math.Max(0, room.BlueFlagScore));
            BroadCast(room.RoomId, oPacket);
        }
    }

    /// <summary>正赛结束前多久发 GameControl(13) 倒计时（官服是最后 10 秒）。</summary>
    internal const int CountdownLeadMs = 10_000;

    /// <summary>
    /// 官服 GameControlPacket **state=13**（终场倒计时）的固定负载，113 字节。
    ///
    /// 抓包（死斗 8 人局）：官服 state=13 / 3 / 4 都是 **125 字节**，结构为
    ///   [4B pid][int state][113B 负载][4B checksum]
    /// 其中 state=13 与 state=3/4 的负载**完全不同**（前者残留 "unEnchan"/"totalCount"，
    /// 后者是 "pireDy"/"engineItemId"），说明官服为倒计时单独存了一份模板。
    ///
    /// 保留用于原有夺旗倒计时；团队死斗使用本局实时刻度构造控制包。
    /// </summary>
    static readonly byte[] ControlCountdownPayload =
    {
        0x6D, 0x64, 0x00, 0x00, 0x00, 0x69, 0x00, 0x6E, 0x00, 0x47, 0x9D, 0xC7, 0x84,
        0x6E, 0x00, 0x63, 0x00, 0x68, 0x00, 0x61, 0x00, 0x6E, 0x43, 0x00, 0x6F, 0x00,
        0x75, 0x00, 0x6E, 0x00, 0x74, 0x00, 0x00, 0x00, 0x75, 0x00, 0x6E, 0x00, 0x45,
        0x00, 0x6E, 0x00, 0x63, 0x00, 0x68, 0x00, 0x61, 0x00, 0x6E, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x6F, 0x00, 0x75, 0x00, 0x6E, 0x00, 0x74, 0x00, 0x00, 0x00, 0x74,
        0x00, 0x6F, 0x00, 0x74, 0x00, 0x61, 0x00, 0x6C, 0x00, 0x43, 0x00, 0x6F, 0x00,
        0x75, 0x00, 0x6E, 0x00, 0x74, 0x00, 0x00, 0x00, 0x65, 0x00, 0x6E, 0x00, 0x74,
        0x00, 0x43, 0x00, 0x6F, 0x00, 0x75, 0x00, 0x6E, 0x00, 0x74, 0x00, 0x00, 0x00,
        0x75, 0x00, 0x72, 0x00, 0x89, 0x7C, 0x70, 0x89, 0xBA
    };

    /// <summary>
    /// 按官服形状发 GameControlPacket：`[pid][int state][113B 模板][checksum]` = 125 字节。
    /// 目前只用于 state=13（倒计时）。
    /// </summary>
    internal static void SendControlFixed(GameRoom room, uint state, uint tick, byte[] payload)
    {
        if (room == null || payload == null)
        {
            return;
        }
        using (OutPacket oPacket = new OutPacket("GameControlPacket"))
        {
            oPacket.WriteUInt(state);
            oPacket.WriteBytes(payload);
            BroadCast(room.RoomId, oPacket);
        }
    }

    static void SendDeathMatchControl(GameRoom room, uint state, uint tick)
    {
        using var packet = new OutPacket("GameControlPacket");
        packet.WriteUInt(state);
        packet.WriteUInt(tick); // 原有短包的刻度字段（包头起 +8）。
        packet.WriteBytes(new byte[5]);
        packet.WriteUInt(tick); // 死斗长包样本中按赛事时序变化的刻度（包头起 +17）。
        packet.WriteBytes(new byte[100]);
        BroadCast(room.RoomId, packet);
    }

    /// <summary>
    /// 夺旗赛/死斗没有冲线，正赛时长由服务端计时：
    /// 到时下发 GameControl(3)，客户端回包后走原有结算流程。
    /// 结束前 <see cref="CountdownLeadMs"/> 毫秒补发一条 GameControl(13)，让客户端显示 10→0 倒计时。
    /// </summary>
    internal static void ArmModeDeadline(GameRoom room, int epoch)
    {
        int duration = GameModes.RaceDurationMs(room.GameType);
        if (duration <= 0)
        {
            return;
        }
        if (Interlocked.CompareExchange(ref room.ModeDeadlineArmed, 1, 0) != 0)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                // 时间基准（实测校准 2026-12-09 23:48）：
                //   客户端的总计时不是从收到 state=1 起算，而是从**加载完成**（约 +2~3 秒）起算，
                //   所以服务端的结束时刻要落在 state=1 + 3000 + duration：
                //     state=1 → +3000 加载 → 客户端开始计正赛时长
                //   倒计时则再提前 CountdownLeadMs：先等 duration+3000-CountdownLeadMs，发 state=13，
                //   再过 CountdownLeadMs 结束。两段之和 = duration + 3000，与客户端计时对齐。
                if (duration > CountdownLeadMs)
                {
                    await Task.Delay(duration + 3000 - CountdownLeadMs).ConfigureAwait(false);
                    if (Volatile.Read(ref room.RaceEpoch) == epoch
                        && room.Started && !room.SettleTriggered && room.EndTicks == 0)
                    {
                        if (room.GameType == GameModes.DeathMatchTeam)
                        {
                            // 与终场 state=3 使用相同提前量，两个刻度约相差最后的 10 秒。
                            SendDeathMatchControl(room, 13, ConvertTick() + 3000);
                        }
                        else
                        {
                            SendControlFixed(room, 13, ConvertTick() + CountdownLeadMs, ControlCountdownPayload);
                        }
                        Log.Info($"[Mode] 房间 {room.RoomId} {GameModes.Name(room.GameType)} 剩余 {CountdownLeadMs / 1000} 秒，下发 GameControl(13) 倒计时");
                    }
                    await Task.Delay(CountdownLeadMs).ConfigureAwait(false);
                }
                else
                {
                    await Task.Delay(duration + 3000).ConfigureAwait(false);
                }
            }
            catch
            {
                return;
            }
            // 只认「本局」的计时：上一局遗留的定时器直接丢弃，
            // 否则它会在下一局里到点触发，把新对局提前结束（3 分钟没到就结束的根因）。
            if (Volatile.Read(ref room.RaceEpoch) != epoch)
            {
                Log.Debug($"[Mode] 房间 {room.RoomId} 丢弃过期到期定时器（局号 {epoch} ≠ 当前 {room.RaceEpoch}）");
                return;
            }
            EndModeRace(room, "时间到");
        });
    }

    /// <summary>结束积分制比赛（夺旗赛打平会先进入加时）。</summary>
    internal static void EndModeRace(GameRoom room, string reason)
    {
        if (room == null || RoomManager.GetRoom(room.RoomId) != room)
        {
            return;
        }
        lock (room.Sync)
        {
            // StartTicks == 0 说明这局已经收尾（InitRoom 会归零），迟到的定时器不能再结束任何东西
            if (!room.Started || room.StartTicks == 0 || room.SettleTriggered || room.EndTicks != 0)
            {
                return;
            }

            if (GameModes.IsTeamFlagMode(room.GameType) && !room.FlagOvertime
                && room.RedFlagScore == room.BlueFlagScore)
            {
                // 正赛打平：GameControl state=6 触发官方的 flag_draw 流程，比分清零重新计时
                room.FlagRegulationTotal = room.RedFlagScore + room.BlueFlagScore;
                room.FlagOvertime = true;
                room.RedFlagScore = 0;
                room.BlueFlagScore = 0;
                uint overtimeTick = ConvertTick() + 2000 + 3000;
                using (OutPacket oPacket = new OutPacket("GameControlPacket"))
                {
                    oPacket.WriteInt(6);
                    oPacket.WriteUInt(overtimeTick);
                    BroadCast(room.RoomId, oPacket);
                }
                BroadcastFlagScore(room);
                Interlocked.Exchange(ref room.ModeDeadlineArmed, 0);
                // 加时属于同一局的延续，沿用当前代际
                ArmModeDeadline(room, Volatile.Read(ref room.RaceEpoch));
                Log.Info($"[Mode] 房间 {room.RoomId} 夺旗赛正赛打平，进入加时 startTick={overtimeTick}");
                return;
            }

            room.SnapshotMembers = DeepCopyMembers(room._IDs);
            if (!room.FlagOvertime)
            {
                // 正赛直接结束时同样记下总夺旗数（加时结束时保留正赛的值）
                room.FlagRegulationTotal = room.RedFlagScore + room.BlueFlagScore;
            }
            room.EndTicks = ConvertTick() + 3000;
            if (room.GameType == GameModes.DeathMatchTeam)
            {
                SendDeathMatchControl(room, 3, room.EndTicks);
            }
            else
            {
                using var oPacket = new OutPacket("GameControlPacket");
                oPacket.WriteInt(3);
                oPacket.WriteUInt(room.EndTicks);
                BroadCast(room.RoomId, oPacket);
            }
            Log.Info($"[Mode] 房间 {room.RoomId} {GameModes.Name(room.GameType)} 结束（{reason}）：" +
                     $"夺旗 {room.RedFlagScore}:{room.BlueFlagScore} 死斗 {room.DeathMatchRedScore}:{room.DeathMatchBlueScore} 加时={room.FlagOvertime}");
            // 积分制模式没有冲线时间可等，客户端收到 GameControl(3) 回报 state=2 后要立刻结算，
            // 否则客户端已经在结算时间点把界面建好，只显示默认的 0:0。定时器仅作兜底。
            Set_settleTrigger(room, GameModes.IsScoreMode(room.GameType) ? 4000 : 10000);
        }
    }

    internal static void Set_settleTrigger(GameRoom room, int intervalMs = 10000)
    {
        // 记下触发时的「局号 + 结束时刻」：迟到的结算定时器不能结算下一局
        int epoch = Volatile.Read(ref room.RaceEpoch);
        uint endTicks = room.EndTicks;
        var onceTimer = new System.Timers.Timer();
        onceTimer.Interval = intervalMs;
        onceTimer.Elapsed += new System.Timers.ElapsedEventHandler((s, _event) =>
        {
            if (Volatile.Read(ref room.RaceEpoch) != epoch || room.EndTicks != endTicks || endTicks == 0)
            {
                Log.Debug($"[Mode] 房间 {room.RoomId} 丢弃过期结算定时器（局号 {epoch} / 结束刻 {endTicks}）");
                return;
            }
            SettleRoom(room, epoch);
        });
        onceTimer.AutoReset = false;
        onceTimer.Start();
    }

    internal static void RecordCampaignFinish(GameRoom room, int id, uint time, bool ai = false)
    {
        lock (room.Sync)
        {
            if (room.StartTicks == 0 || room.SettleTriggered || time == 0 || time == uint.MaxValue)
            {
                return;
            }
            if (ai && (id < 4 || id >= 4 + Math.Min(room.StartedPlayerCount, 4)))
            {
                return;
            }
            if (!room.TimeData.TryAdd(id, time))
            {
                return;
            }
            using (OutPacket outPacket = new OutPacket("GameRaceTimePacket"))
            {
                outPacket.WriteInt(id);
                outPacket.WriteUInt(time);
                BroadCast(room.RoomId, outPacket);
            }
            Log.Debug($"[挑战赛] 房间 {room.RoomId} 冲线 ID={id} AI={ai} Time={time}");
            if (room.EndTicks == 0)
            {
                room.SnapshotMembers = DeepCopyMembers(room._IDs);
                room.EndTicks = ConvertTick() + 10000;
                // AI 先冲线也必须走挑战赛的完整 state=3，不能发普通赛的短包。
                SendControlEcho(room, 3, room.EndTicks);
                Set_settleTrigger(room);
            }
        }
    }

    /// <summary>
    /// 结算一个房间：先发 GameNextStage + GameResult，最后才发 GameControl(state=4)。
    /// 抓包（夺旗赛/死斗/挑战者）都是这个顺序；反过来先发 state=4 时，客户端会用默认值
    /// 把结算阶段建好，夺旗赛的队伍比分就变成 0:0。
    /// </summary>
    internal static void SettleRoom(GameRoom room, int? expectedEpoch = null)
    {
        if (room == null)
        {
            return;
        }

        lock (room.Sync)
        {
            if (room.SettleTriggered || !room.Started || room.StartTicks == 0 || room.EndTicks == 0
                || (expectedEpoch.HasValue && expectedEpoch.Value != room.RaceEpoch))
            {
                return;
            }
            room.SettleTriggered = true;
        }

        bool scoreMode = GameModes.IsScoreMode(room.GameType);
        bool teamFlag = GameModes.IsTeamFlagMode(room.GameType);
        bool deathMatch = room.GameType == GameModes.DeathMatchTeam;
        var menbers = room.SnapshotMembers ?? room._IDs; // 优先用结束瞬间快照
        var timeData = new Dictionary<int, uint>(room.TimeData);
        room.SnapshotMembers = null; // 用后清除

        int startedPlayerCount = room.StartedPlayerCount;
        uint playedTrack = room.RaceTrack;
        uint settleTick = room.EndTicks + (deathMatch || GameModes.IsChallenger(room.GameType) ? 3000u : 6000u);
        int retryRoomId = room.RoomId;
        byte retryMode = room.ModeByte;

        InitRoom(room);

        // 官服赢局与败局的发包顺序相同：NextStage → Result → 完整 state=4。
        // 是否续局由结算决定：赢且未到第三局才等客户端申请下一局。
        if (GameModes.CampaignSeriesEnabled && GameModes.IsChallenger(room.GameType))
        {
            int thisRound = room.CampaignRound;
            var campaign = GameResultPacket(room, menbers, timeData, startedPlayerCount, playedTrack);
            SendControlEcho(room, 4, settleTick);

            if (campaign.Final)
            {
                room.CampaignRound = 1;
                room.CampaignPending = false;
                Log.Info($"[挑战赛] 房间 {room.RoomId} 第 {thisRound} 局{(campaign.Won ? "通关" : "失败")}，结算已发，等客户端回房间");
                return;
            }

            room.CampaignRound++;
            room.CampaignPending = true;
            Log.Info($"[挑战赛] 房间 {room.RoomId} 第 {thisRound} 局结算已发，等客户端申请第 {room.CampaignRound} 局");
            // 看门狗：客户端 7 秒内既不发 GrFinalRequest、也不申请下一局，就判定它没进结算画面。
            // 见 ArmCampaignWatchdog 里为什么是 7 秒而不是原来的 60 秒。
            ArmCampaignWatchdog(room, CampaignResultAckMs, "结算画面");
            return;
        }
        if (GameModes.IsChallenger(room.GameType))
        {
            // 三局制开关关掉时的回退：照常 state=4 回房间，局数归零
            room.CampaignRound = 1;
            room.CampaignPending = false;
        }

        if (scoreMode)
        {
            // 结算前再同步一次最终比分，保证客户端进结算阶段时缓存的是终局比分
            if (teamFlag)
            {
                BroadcastFlagScore(room);
            }
            GameResultPacket(room, menbers, timeData, startedPlayerCount, playedTrack);
        }

        if (deathMatch)
        {
            SendDeathMatchControl(room, 4, settleTick);
        }
        else
        {
            using var outPacket = new OutPacket("GameControlPacket");
            outPacket.WriteInt(4);
            outPacket.WriteUInt(settleTick);
            BroadCast(retryRoomId, outPacket);
        }

        if (!scoreMode)
        {
            GameResultPacket(room, menbers, timeData, startedPlayerCount, playedTrack);
        }
        else if (teamFlag)
        {
            // 部分客户端在 state=4 之后才创建结算界面，这里补一帧终局比分
            BroadcastFlagScore(room);
        }

        // 结算画面（领奖台/名次）已经拿到本局分配的车了，这里才清空 RP 分配：
        // 玩家回到房间后再请求槽位，就会显示自己装备的车（官服也是这样，大厅不保留 RP 车）。
        room.RpKarts.Clear();

        int firstID = room.Ranking.FirstOrDefault(x => x.Value == 0).Key;
        if (room.RoomMaster < 8 && RoomManager.TryGetIdDetail(room.RoomId, firstID) is Player p1)
        {
            room.RoomMaster = firstID;
            p1.PlayerType = GameRoom.PlayerTypeRoomMaster;
        }
        else if (room.GetOBCount() < 1 && RoomManager.TryGetIdDetail(room.RoomId, firstID) is Player p2)
        {
            room.RoomMaster = firstID;
            p2.PlayerType = GameRoom.PlayerTypeRoomMaster;
        }
        Log.Info($"EndTicks = {room.EndTicks + 6000}");
    }

    /// <summary>
    /// 挑战赛结算后，客户端多久没反应就判定它没进结算画面。
    ///
    /// 实测（01:19 / 09:51 两局，现象完全一致）：结算包 + state=4 发出后，客户端
    /// **一个包都不回**（官服那局 6.4 秒必发 `GrFinalRequestPacket`），约 **9.6 秒后自己把 TCP 关掉**。
    /// 原来的兜底是 60 秒 —— 等它醒来客户端早断线了。7 秒卡在「官服 6.4 秒确认」之后、
    /// 「客户端 9.6 秒放弃」之前，用其它模式验证过的「最小 state=4 = 回房间」把客户端捞回来。
    ///
    /// 注意：这里的目的**只是止血**，不是让三局制生效。真要三局连打，得让客户端进结算画面
    /// （发得出 GrFinalRequest），那是结算包内容的问题，见 长期记忆 8.39 / 8.40。
    ///
    /// 2026-11-17 10:33 那局又测出一条：7 秒时发**12 字节的最小 GameControl(state=4)**
    /// 会让客户端 0.5 秒后立刻断开（10:10、10:33 两次复现），而不发则能撑到约 10 秒。
    /// 官服抓包里**从来没有 12 字节的 GameControl**（state=1/3/4 全是 84/88 字节），
    /// 说明这个最小包在挑战赛状态下是非法的 —— 已经废掉，改用完整回声，且只在客户端还活着时才发。
    /// </summary>
    const int CampaignResultAckMs = 12000;

    /// <summary>客户端已确认结算（发过 GrFinalRequest）、正等它申请下一局时的最长等待（官服实测 ~21 秒）。</summary>
    const int CampaignNextRoundMs = 25000;

    /// <summary>
    /// 挑战赛续局看门狗。<paramref name="stage"/> 只用于日志。
    /// 到点后如果 <see cref="GameRoom.CampaignPending"/> 还是真，就按「这一局到此为止」处理：
    /// 下发其它模式通用的最小 `GameControlPacket(state=4)`（回房间），局数归 1。
    /// </summary>
    static void ArmCampaignWatchdog(GameRoom room, int delayMs, string stage)
    {
        int roomId = room.RoomId;
        // 自增不需要原子：只靠「代号不相等就退出」判失效，最坏情况是多挂一个多余的定时器，
        // 而那个定时器醒来时同样会因为代号不符 / CampaignPending 已清而直接返回。
        int gen = ++room.CampaignWatchdogGen;
        var timer = new System.Timers.Timer(delayMs);
        timer.AutoReset = false;
        timer.Elapsed += (s, e) =>
        {
            try
            {
                timer.Stop();
                timer.Dispose();
            }
            catch
            {
            }
            if (RoomManager.GetRoom(roomId) != room) return;        // 房间没了
            if (room.CampaignWatchdogGen != gen) return;            // 已经被新的看门狗取代
            if (!room.CampaignPending) return;                      // 客户端已经往下走了

            room.CampaignPending = false;
            room.CampaignRound = 1;
            // 2026-11-17 10:33：这里原来无条件发 12 字节的最小 GameControl(state=4)，
            // 实测客户端收到后 0.5 秒就断开（官服从没发过这个长度）。改成先看客户端还在不在，
            // 活着才用 84/88 字节的完整回声把它捞回房间；已经断开的只清理房间，不再发无用的包。
            bool alive = false;
            foreach (RoomMember m in room._IDs)
            {
                if (m is Player ap && ap.Session?.Client != null && ap.Session.Client.IsAlive)
                {
                    alive = true;
                    break;
                }
            }
            Log.Warn($"[挑战赛] 房间 {roomId} 在「{stage}」阶段等了 {delayMs / 1000} 秒没有任何客户端回应"
                     + $"（客户端存活={alive}），按单局处理");
            if (alive)
            {
                ReturnToRoomAfterCampaign(room);
            }
        };
        timer.Start();
    }

    /// <summary>挑战赛兜底：用该客户端自己的 state=0 模板回声一份 state=4，让客户端回到房间。</summary>
    static void ReturnToRoomAfterCampaign(GameRoom room)
    {
        try
        {
            SendControlEcho(room, 4, ConvertTick());
            Log.Info($"[挑战赛] 房间 {room.RoomId} 已广播「回房间」GameControl(state=4)");
        }
        catch (Exception ex)
        {
            Log.Warn($"[挑战赛] 房间 {room.RoomId} 回房间包发送失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 客户端发来 `GrFinalRequestPacket`：说明它**真的进过结算画面**了，三局制有戏，
    /// 只是还要等它申请下一局（官服 ~21 秒）。把 7 秒的止血看门狗换成 25 秒的长等待。
    /// </summary>
    internal static void OnCampaignFinalRequest(int roomId)
    {
        var room = RoomManager.GetRoom(roomId);
        if (room == null || !room.CampaignPending) return;
        Log.Info($"[挑战赛] 房间 {roomId} 客户端已完成结算画面，等它申请第 {room.CampaignRound} 局（最长 {CampaignNextRoundMs / 1000} 秒）");
        ArmCampaignWatchdog(room, CampaignNextRoundMs, "申请下一局");
    }


    /// <summary>
    /// 建房失败必须回包。客户端发完 ChCreateRoomRequestPacket 后一直在等 ChCreateRoomReplyPacket，
    /// 静默 return 会让客户端永远卡在"创建中"，表现就是第二次建房（房主还没从上个房间的映射里清干净）
    /// 时游戏卡死/崩溃。同时把刚创建出来的空房间回收掉，避免残留幽灵房。
    /// </summary>
    internal static void ChCreateRoomFailReply(SessionGroup Parent, GameRoom room, byte gameType)
    {
        RoomManager.RemoveRoom(room);
        using (OutPacket oPacket = new OutPacket("ChCreateRoomReplyPacket"))
        {
            oPacket.WriteByte(0);
            oPacket.WriteByte(0);
            oPacket.WriteByte(0);
            oPacket.WriteEncByte(gameType);
            Parent.Client.Send(oPacket);
        }
    }

    public static void GrSlotDataPacket(int roomId)
    {
        var room = RoomManager.GetRoom(roomId);
        if (room == null || room.Started)
        {
            return;
        }
        using (OutPacket outPacket = new OutPacket("GrSlotDataPacket"))
        {
            GrSlotDataPacket(roomId, outPacket);
            BroadCast(roomId, outPacket);
        }
    }

    internal static void StopGame(int roomId, SessionGroup Parent)
    {
        var room = RoomManager.GetRoom(roomId);
        using (OutPacket outPacket = new OutPacket("PcSlaveNotice"))
        {
            outPacket.WriteString("结束游戏");
            BroadCast(roomId, outPacket, Parent.Client.Nickname);
        }
        using (OutPacket outPacket = new OutPacket("GameControlPacket"))
        {
            outPacket.WriteInt(4);
            outPacket.WriteUInt(ConvertTick());
            BroadCast(roomId, outPacket);
        }
        InitRoom(room);
        using (OutPacket outPacket = new OutPacket("GameResultPacket"))
        {
            outPacket.WriteByte(0);
            outPacket.WriteInt(0); // player count
            outPacket.WriteInt(0); // AI count
            outPacket.WriteBytes(new byte[34]);
            outPacket.WriteHexString("FF FF FF FF 00 00 00 00 00");
            BroadCast(roomId, outPacket);
        }
    }

    static void InitRoom(GameRoom room)
    {
        foreach (RoomMember member in room._IDs)
        {
            if (member is Player p)
            {
                p.PlayerType = 2;
                p.LastPacketReceived = 0;
            }
        }
        foreach (RoomMember member in room.ObIDs)
        {
            if (member is Player p)
            {
                p.LastPacketReceived = 0;
            }
        }
        room.Started = false;
        room.StartTicks = 0;
        room.StartedPlayerCount = 0;
        Interlocked.Exchange(ref room.StartArmed, 0);
        room.Ready.Clear();
        room.TimeData.Clear();
        room.Ranking.Clear();
        // RP 分配在这里先**保留**：结算/领奖台要在同一份槽位数据下显示本局分配的车。
        // 真正的清空放在 SettleRoom 发完 state=4 之后（见 ClearRpAssignAfterSettle）。
        room.redGauge = 0f;
        room.blueGauge = 0f;
        // 注意：夺旗/死斗积分必须保留到 GameResultPacket 结算之后再清理，
        // 因此这里不调用 ResetModeScores（下一局 startTrigger 会重置）。
        Interlocked.Exchange(ref room.StartGate, 0);
        // 每局收尾时清掉挑战赛续局标记：下一局要么是新的开局请求，要么等结算后重新 arm
        room.CampaignContinue = false;
        room.CampaignPending = false;
    }

    static void GrSlotDataPacket(int roomId, OutPacket outPacket, bool enter = false, string nickname = "", uint? trackOverride = null)
    {
        bool ob = false;
        if (!string.IsNullOrEmpty(nickname))
        {
            var profileConfig = Profile.ProfileService.GetProfileConfig(nickname);
            if (profileConfig?.Rider != null)
            {
                uint pmap = profileConfig.Rider.pmap;
                ob = (pmap == 718 || pmap == 590);
            }
        }

        var room = RoomManager.GetRoom(roomId);
        if (room == null)
        {
            return;
        }

        // 官服最小抓包实测：槽位包 +0 是「已选地图 hash」，全部随机时写 0；
        // 我们原来直接把随机选项码(0~40)写进去 → 客户端把它当具体图，显示成「极难随机」。
        // AI 房在建房时就固定了一张「支持 AI」的图，槽位包要把具体 hash 下发（官服行为）；
        // 普通房仍下发随机选项码（room.track）。
        uint trackField = trackOverride ?? (room.AiFixedTrack && room.trackTemp != 0 ? room.trackTemp : room.track);
        if (!trackOverride.HasValue && trackField <= 40 && GameModes.IsFlagMode(room.GameType)) trackField = 0;
        outPacket.WriteUInt(trackField); // track name hash（开局包用实际随机到的地图）
        outPacket.WriteInt(0);
        outPacket.WriteBytes(room.RoomData); // 32
        outPacket.WriteInt(room.RoomMaster); // RoomMaster

        // 保留区 11 字节：官服抓包（挑战赛，模式 17）逐字节比对确认，
        // 第 3~6 字节 = AI 战队 id、第 7~10 字节 = 难度，其余字节恒为 0。
        // 客户端把这两个值回读成"当前选的战队/难度"，全写 0 等于没选战队。
        outPacket.WriteBytes(new byte[2]);
        outPacket.WriteInt(room.CampaignId);
        outPacket.WriteInt(room.CampaignDifficulty);
        outPacket.WriteByte(0);

        if (GameModes.IsChallenger(room.GameType))
        {
            // 挑战赛（模式 17）官服抓包逐字节核对（_work/ch_tail.py、ch_walk2.py）：
            //  1) 真人坐在 0~3 号格 —— 槽位包末尾 8 个 int 是「每格成员 ID」，
            //     4 人房里官服是 0,1,2,3,-1,-1,-1,-1；1 人房是 0,-1,-1,-1,-1,-1,-1,-1。
            //  2) closeCount 恒为 0（不锁格）。
            //  3) 紧接着的 16 字节是「对面 AI 战队所占的格子号」：1/2/3/4 人房里依次是
            //     {4} / {4,5} / {4,5,6} / {4,5,6,7}，不足补 0。
            //     客户端按这个列表把所选战队的 AI 画到对面，1 人房只画 1 个 AI（与官服表现一致）。
            outPacket.WriteInt(0);
            int aiSlotCount = Math.Min(room.GetPlayerCount(), 4);
            for (int i = 0; i < 4; i++)
            {
                outPacket.WriteInt(i < aiSlotCount ? 4 + i : 0);
            }
        }
        else
        {
            outPacket.WriteInt(room.CloseSlotIds.Count); // 房间格子锁定数量 格子ID byte
            foreach (var slotId in room.CloseSlotIds)
            {
                outPacket.WriteByte(slotId);
            }
            outPacket.WriteBytes(new byte[16]);
        }

        /* ---- Player ---- */
        foreach (RoomMember member in room._IDs)
        {
            if (member is Player p)
            {
                var rawConfig = ProfileService.GetProfileConfig(p.Nickname);
                // 档案反序列化不完整（Rider/RiderItem 缺失）时用空档案兜底，仅对缺失内容补默认值
                bool profileComplete = rawConfig?.Rider != null && rawConfig?.RiderItem != null;
                var pConfig = profileComplete ? rawConfig : new ProfileConfig();
                if (!profileComplete)
                {
                    Log.Info($"[GrSlotDataPacket] Warning: ProfileConfig incomplete for player {p.Nickname}, using defaults");
                }

                if (Log.IsPacketTraceEnabled)
                {
                    Log.Debug($"Player Nickname = {p.Nickname}, ID = {p.ID}, SlotId = {p.SlotId}");
                }
                if (enter)
                {
                    outPacket.WriteInt(3);
                }
                else
                {
                    outPacket.WriteInt(p.PlayerType); // Player Type, 2 = RoomMaster, 3 = AutoReady, 4 = Observer, 5 = Preparing, 7 = AI
                }
                 outPacket.WriteUInt(p.UserNo);
                IPEndPoint client = ClientManager.ClientToIPEndPoint(pConfig.Rider.ClientId);
                // 端点无法解析时仅对该字段补占位，其余内容照常写入
                outPacket.WriteEndPoint(client == null ? new IPEndPoint(IPAddress.Any, 0) : new IPEndPoint(client.Address, pConfig.Rider.P2pPort));
                outPacket.WriteEndPoint(new IPEndPoint(IPAddress.Any, 0));
                // 房间名关键字功能：识别“比赛”（隐藏昵称/装备）
                if (room.RoomName.Contains("比赛") && !string.IsNullOrEmpty(nickname) && nickname != p.Nickname && !ob)
                {
                    outPacket.WriteString("跑跑卡丁车");
                    outPacket.WriteShort(0);
                    outPacket.WriteShort(0);
                    outPacket.WriteShort(0);
                    GameSupport.GetRider(nickname, outPacket);
                    outPacket.WriteString("");
                }
                else
                {
                    outPacket.WriteString(p.Nickname);
                    outPacket.WriteShort(pConfig.Rider.Emblem1);
                    outPacket.WriteShort(pConfig.Rider.Emblem2);
                    outPacket.WriteShort(0);
                    GameSupport.GetRider(p.Nickname, outPacket);
                    outPacket.WriteString(pConfig.Rider.Card);
                }
                outPacket.WriteUInt(pConfig.Rider.RP);
                if (room.IsTeamMode || GameModes.IsChallenger(room.GameType))
                {
                    outPacket.WriteByte(p.Team);
                }
                else
                {
                    outPacket.WriteByte(0);
                }

                if (room.Ranking.ContainsKey(p.ID))
                {
                    outPacket.WriteInt(room.Ranking[p.ID]);
                }
                else
                {
                    int nextValue = room.Ranking.Count;
                    room.Ranking[p.ID] = nextValue;
                    outPacket.WriteInt(nextValue);
                }

                outPacket.WriteBytes(new byte[30]);

                outPacket.WriteInt(1500);
                outPacket.WriteInt(1499);
                outPacket.WriteInt(0);
                outPacket.WriteInt(2000);
                outPacket.WriteInt(5);
                outPacket.WriteHexString("FF 00 00 00");

                outPacket.WriteByte(pConfig.Rider.LicenseLevel); // 玩家真实驾照等级
                // Logo 可以是 0，是否入会以及展示内容全部以俱乐部存储为准
                ClubInfo club = ClubStore.GetByNickname(p.Nickname);
                if (club == null)
                {
                    outPacket.WriteString("");
                    outPacket.WriteInt(0);
                }
                else
                {
                    outPacket.WriteString(club.Name);
                    outPacket.WriteInt(club.Logo);
                }
                outPacket.WriteBytes(new byte[19]);
            }
            else if (member is Ai a)
            {
                Log.Debug($"Ai ID = {a.ID}, SlotId = {a.SlotId}");
                outPacket.WriteInt(7);
                outPacket.WriteShort(a.Character);
                outPacket.WriteShort(a.Rid);
                outPacket.WriteShort(a.Kart);
                outPacket.WriteShort(a.Balloon);
                outPacket.WriteShort(a.HeadBand);
                outPacket.WriteShort(a.Goggle);
                if (room.IsTeamMode || GameModes.IsChallenger(room.GameType))
                {
                    outPacket.WriteByte(a.Team);
                }
                else
                {
                    outPacket.WriteByte(0);
                }
            }
            else if (member is Close close)
            {
                outPacket.WriteInt(close.PlayerType);
            }
            else
            {
                outPacket.WriteInt(0);
            }
        }

        /* ---- Observer ---- */
        foreach (RoomMember member in room.ObIDs)
        {
            if (member is Player p)
            {
                var rawConfig = ProfileService.GetProfileConfig(p.Nickname);
                // 档案反序列化不完整时用空档案兜底，仅对缺失内容补默认值
                bool profileComplete = rawConfig?.Rider != null;
                var pConfig = profileComplete ? rawConfig : new ProfileConfig();
                if (!profileComplete)
                {
                    Log.Info($"[GrSlotDataPacket] Warning: ProfileConfig incomplete for observer {p.Nickname}, using defaults");
                }
                outPacket.WriteInt(p.PlayerType);
                 outPacket.WriteUInt(p.UserNo);
                IPEndPoint client = ClientManager.ClientToIPEndPoint(pConfig.Rider.ClientId);
                // 端点无法解析时仅对该字段补占位，其余内容照常写入
                outPacket.WriteEndPoint(client == null ? new IPEndPoint(IPAddress.Any, 0) : new IPEndPoint(client.Address, pConfig.Rider.P2pPort));
                outPacket.WriteEndPoint(new IPEndPoint(IPAddress.Any, 0));
                outPacket.WriteString(p.Nickname);
            }
            else
            {
                outPacket.WriteInt(0);
            }
        }

        Position(roomId, outPacket);
    }

    internal static void GrSessionDataPacket(SessionGroup Parent)
    {
        int roomId = RoomManager.TryGetRoomId(Parent.UserNo);
        var room = RoomManager.GetRoom(roomId);
        if (room == null)
        {
            return;
        }

        int playerCount = room.GetPlayerCount();
        int totalMembers = room.GetCount();

        // 按需求放开所有人数限制：组队/个人都不再校验参赛人数与队伍平衡，
        // 单人（含个人竞速赛单跑）也能直接开局。
        Log.Info($"[Start] 房间 {room.RoomId} 不校验人数（参赛者 {totalMembers} 人，红队 {room.GetTeamMemberCount(1)} / 蓝队 {room.GetTeamMemberCount(2)}，模式 {room.GameType}），直接开局");

        if (playerCount < 1)
        {
            using (OutPacket oPacket = new OutPacket("GrReplyStartPacket"))
            {
                oPacket.WriteInt(2);
                Parent.Client.Send(oPacket);
            }
            return;
        }

        // 挑战赛三局制：这一局是「结算后客户端申请继续」，玩家还在结算画面里，
        // 不可能点准备，所以要跳过准备校验；同时别把局数重置回 1。
        // 续局两个硬条件：结算后挂起了 Pending，且局数落在 2..上限之间。
        // 加上界是防「三局打完仍被当成续局」——那样 CampaignRound 会一路涨到 4、5，
        // 尾段越界被 clamp 成 3，客户端永远以为还有下一盘（三局结束后进第 4 局的另一个入口）。
        bool campaignContinue = room.CampaignPending
            && GameModes.IsChallenger(room.GameType)
            && room.CampaignRound > 1
            && room.CampaignRound <= GameModes.CampaignMaxRounds;
        room.CampaignPending = false;
        room.CampaignContinue = campaignContinue;
        if (GameModes.IsChallenger(room.GameType))
        {
            Log.Info($"[挑战赛] 房间 {room.RoomId} 开局：续局={campaignContinue} 局数={room.CampaignRound}"
                     + $"（上限 {GameModes.CampaignMaxRounds}，Pending 已被消费）");
        }

        // 全员准备校验：还有队友没点准备时不允许开局（单跑/AI 不受影响）
        if (!campaignContinue && !EnsureAllPlayersReady(room, Parent, "GrRequestStart"))
        {
            return;
        }

        // 原子开局门闩：两人同时点开始、或客户端重发开始包时，只有第一个请求能真正开局。
        // 原实现没有这层保护，两条路径会各自 GetRandomTrack 并覆盖 room.trackTemp，
        // 导致不同客户端进不同赛道。
        if (Interlocked.CompareExchange(ref room.StartGate, 1, 0) != 0)
        {
            Log.Warn($"[Start] 房间 {room.RoomId} 正在开局，忽略重复请求（{Parent.Client.Nickname}）");
            return;
        }

        try
        {
            uint favoriteTrack = 0;
            lock (room.Sync)
            {
                if (room.FavoriteTracks != null)
                {
                    if (!room.FavoriteTracks.Prepare(room, out bool changed))
                    {
                        room.CampaignPending = campaignContinue;
                        room.CampaignContinue = false;
                        using var deny = new OutPacket("GrReplyStartPacket");
                        deny.WriteInt(DenyStartDenied);
                        Parent.Client.Send(deny);
                        if (RoomManager.GetPlayer(roomId, Parent.UserNo) is Player player)
                            GrRiderTalkPacket.SendPrivateLines(Parent, player.ID, "星标列表中没有适合当前模式的赛道，请刷新或关闭星标随机。");
                        return;
                    }
                    if (changed) GrSlotDataPacket(roomId);
                    favoriteTrack = room.track;
                }
                room.Started = true;
                // 开局后不再允许凭邀请进入；若中途退回等待房间，也必须重新邀请。
                RoomInvitationStore.RevokeRoom(room.RoomId, room);
            }
            room.StartedPlayerCount = playerCount;
            // 挑战赛三局制：只有「从房间重新开打」才回到第 1 局；中途续局要保留当前局数
            if (GameModes.IsChallenger(room.GameType) && !campaignContinue)
            {
                room.CampaignRound = 1;
            }
            // 续局不再重复记分/重置稀有道具（会把这局的统计算两遍）
            if (!campaignContinue)
            {
                RoomScore.OnRaceStart(room);   // 记录本局参赛者，掉线者结算时按未完成计
                room.ResetRareItems(); // 每局重置「天使/道具锁/闪电」计数
            }

            bool ai = room.GetAiCount() > 0;
            // AI 房在建房时已固定地图（官服行为）：开局不再随机，避免 AI 房跑到不支持的图上。
            uint track = favoriteTrack != 0 ? favoriteTrack
                : room.AiFixedTrack && room.trackTemp != 0
                ? room.trackTemp
                : RandomTrack.GetRandomTrack(room.TrackRotation, room.RandomTrackGameType, room.track, ai,
                    GameModes.TrackGameType(room.GameType), GameModes.IsChallenger(room.GameType),
                    GameModes.IsRpMode(room.GameType), GameModes.IsRpSpeedMode(room.GameType));
            room.trackTemp = track;
            room.RaceTrack = track;
            // 抽到的地图必须留痕：出问题时能一眼看出是哪张图（随机图导致闪退的排查依赖这条）
            Log.Info($"[Start] 房间 {room.RoomId} 抽到地图：{RandomTrack.GetTrackName(track)} (0x{track:X8})，随机选项={room.track}");

            // AI 参数必须"每局生成一次、所有人复用"：原实现放在按玩家发送的循环里，
            // 每个客户端拿到的 AI 速度都不同，必然不同步。
            room.PrepareAiSpecs();

            // RP 赛：每局开赛前重新抽签分配车辆（官服抓包：赛前重发 GrSlotDataPacket 换 Set_Kart）
            if (room.IsRpRoom)
            {
                RpKartPools.AssignForRace(room);

                // 官服抓包：分配完车辆会先单独广播一份 GrSlotDataPacket（换 Set_Kart），再发开赛包。
                // 这里照做：有些客户端只认槽位包的车辆变化。
                try
                {
                    using (OutPacket rpSlot = new OutPacket("GrSlotDataPacket"))
                    {
                        GrSlotDataPacket(roomId, rpSlot);
                        BroadCast(roomId, rpSlot);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"[RP] 房间 {roomId} 广播分配后的槽位失败：{ex.Message}");
                }
            }

            using (OutPacket oPacket = new OutPacket("GrReplyStartPacket"))
            {
                oPacket.WriteInt(0);
                Parent.Client.Send(oPacket);
            }

            // 开赛包即将下发：以这一刻作为缓冲计时起点（对齐官方 3.99~4.17s）
            room.StartPacketTicks = Environment.TickCount64;
            room.StartControlTemplate.Clear();   // 上一局的 state=0 模板不要带到这局

            // 重置 UDP 心跳计数：从现在起每个 UDP 包算一次
            room.Heartbeat.Clear();
            foreach (RoomMember hbMember in room._slots)
            {
                if (hbMember is Player hbPlayer && !string.IsNullOrEmpty(hbPlayer.Nickname))
                {
                    room.Heartbeat[hbPlayer.UserNo] = 0;
                }
            }
            room.ReadinessCollect = true;

            foreach (RoomMember member in room.ObIDs)
            {
                if (member is Player p)
                {
                    GrCommandStartPacket(roomId, p);
                }
            }

            foreach (RoomMember member in room._IDs)
            {
                if (member is Player p)
                {
                    GrCommandStartPacket(roomId, p);
                }
            }
        }
        catch (Exception ex)
        {
            // 开局失败时复位房间状态，避免房间永久卡在 Started 导致无法进入/无法解散
            Log.Error($"[GrSessionDataPacket] 开局失败 room={room.RoomId}", ex);
            room.Started = false;
            room.StartedPlayerCount = 0;
        }
        finally
        {
            Interlocked.Exchange(ref room.StartGate, 0);
        }
    }

    static void GrCommandStartPacket(int roomId, Player p)
    {
        var room = RoomManager.GetRoom(roomId);
        // 挑战者模式下发 GrCommandStartAiPacket（抓包确认），正文结构与普通开局包一致
        string startPacketName = GameModes.UsesAiStartPacket(room.GameType)
            ? "GrCommandStartAiPacket"
            : "GrCommandStartPacket";
        using (OutPacket oPacket = new OutPacket(startPacketName))
        {
            oPacket.WriteUInt((uint)PacketName.GrSessionDataPacket);
            GrSessionDataPacket(p.Nickname, oPacket);

            oPacket.WriteUInt((uint)PacketName.GrSlotDataPacket);
            // 夺旗/死斗开局包里的槽位数据必须带“实际随机到的地图”，
            // 否则客户端会按 track=0 自行随机到非本模式地图，进图即闪退。
            // 只有「必须限定地图类型」的模式（夺旗/死斗/RP 道具）才把实际随机到的地图写进内嵌槽位包。
            // 挑战赛不要写：实测（23:41 那版 AI 会动）内嵌槽位包的 track 是 room.track（=0），
            // 改成实际地图之后 AI 反而不动了，先退回旧行为。
            bool forceTrackType = GameModes.TrackGameType(room.GameType) != null
                                  && !GameModes.IsChallenger(room.GameType);
            GrSlotDataPacket(roomId, oPacket, true, p.Nickname, forceTrackType ? room.RaceTrack : null);
            oPacket.WriteInt();

            //kart data
            ushort KartID = ProfileService.GetProfileConfig(p.Nickname)?.RiderItem?.Set_Kart ?? 0;
            ushort FlyingPetID = ProfileService.GetProfileConfig(p.Nickname)?.RiderItem?.Set_FlyingPet ?? 0;
            // RP 赛：用本局分配到的那辆车（素车：不叠加任何改装/飞宠）
            bool rpKart = false;
            bool rpGood = false;
            if (room.IsRpRoom && room.RpKarts.TryGetValue(p.UserNo, out var rpAssign))
            {
                rpKart = true;
                rpGood = rpAssign.IsGood;
                KartID = rpAssign.KartId;
                FlyingPetID = rpAssign.PetId;   // 好运车配飞宠，霉运车为 0
            }
            if (rpKart)
            {
                // 飞宠的效果来自规格块里的 FlyingPet.* 加成，必须把分配到的飞宠传进去（原来固定 0 → 飞宠没效果）
                StartGameData.GetDefaultSpac(oPacket, p.Nickname, room.SpeedType, KartID, FlyingPetID);
            }

            else if (room.RoomName.Contains("原版"))
            {
                StartGameData.GetDefaultSpac(oPacket, p.Nickname, room.SpeedType, KartID, 0);
            }
            else
            {
                StartGameData.GetKartSpac(oPacket, p.Nickname, room.SpeedType, KartID, FlyingPetID);
            }

            oPacket.WriteInt(room.GetAiCount()); //AI count
            if (room.GetAiCount() > 0)
            {
                // 复用开局时生成的一份 AI 参数（原实现在这里逐人重新随机 → 各家 AI 速度不一致）
                for (int j = 0; j < room.GetAiCount(); j++)
                {
                    float[] spec = room.GetAiSpec(j);
                    oPacket.WriteEncFloat(spec[0]);
                    oPacket.WriteEncFloat(spec[1]);
                    oPacket.WriteEncFloat(spec[2]);
                    oPacket.WriteEncFloat(spec[3]);
                    oPacket.WriteEncFloat(spec[4]);
                    oPacket.WriteEncFloat(spec[5]);
                }
            }
            oPacket.WriteUInt(room.RaceTrack); //track name hash
            oPacket.WriteString("008a000445d4dd3c21fc030e");
            oPacket.WriteInt(10000);

            // AI 等级列表（官服抓包逐字节核对，_work/ch_tail_struct.py / ch_ai_count.py）：
            //   10000 之后是 [int n][n × ushort 等级]，然后才是 MissionInfo。
            //   普通模式官服 n=0（我们原来写死一个 int 0，正好等价）；
            //   挑战赛 n = 对面 AI 数（= 真人数，最多 4，与槽位包里的 AI 格子一一对应），等级 24。
            int aiLevelCount = 0;
            if (GameModes.IsChallenger(room.GameType))
            {
                aiLevelCount = Math.Min(room.GetPlayerCount(), 4);
            }
            oPacket.WriteInt(aiLevelCount);
            for (int j = 0; j < aiLevelCount; j++)
            {
                oPacket.WriteUShort(AI.GetCampaignAiLevel(room.CampaignDifficulty));
            }
            oPacket.WriteUInt((uint)PacketName.MissionInfo);
            oPacket.WriteHexString("00 00 00 00 00 00 00 00 00 00 FF FF FF FF 00 00 00 00 00 00 00 00 00");
            if (GameModes.UsesAiStartPacket(room.GameType))
            {
                // GrCommandStartAiPacket 在基础开局包后追加：一个 int + 一个「空字符串」。
                // 官服挑战赛实测第一局 19、后两局 21 / 22（第二项恒 0 = 字符串长度 0）。
                // 我方原来写 0,0；先按房间所选战队 id 下发（默认 19，与官服第一局一致）。
                oPacket.WriteInt(GameModes.IsChallenger(room.GameType) ? room.CampaignId : 0);
                oPacket.WriteInt(0);
            }
            //oPacket.WriteString("[applied param]\r\ntransAccelFactor='1.8555' driftEscapeForce='4720' steerConstraint='24.95' normalBoosterTime='3860' \r\npartsBoosterLock='1' \r\n\r\n[equipped / default parts param]\r\ntransAccelFactor='1.86' driftEscapeForce='2120' steerConstraint='2.7' normalBoosterTime='860' \r\n\r\n\r\n[gamespeed param]\r\ntransAccelFactor='-0.0045' driftEscapeForce='2600' steerConstraint='22.25' normalBoosterTime='3000' \r\n\r\n\r\n[factory enchant param]\r\n");
            Log.Debug($"Track : {RandomTrack.GetTrackName(room.RaceTrack)}");

            // 道具 RP 的「道具换位卡」：客户端收到 GrGetBokbulBokSlotChanger 才会给卡。
            // 按这名玩家本局车的等级取概率（好运默认 30% / 霉运默认 0%），抽中才单独发给他。
            if (rpKart && GameModes.IsRpItemMode(room.GameType))
            {
                try
                {
                    int cardChance = RpKartPools.GetCardChance(rpGood ? RpPoolKind.Good : RpPoolKind.Bad);
                    if (cardChance >= 100 || (cardChance > 0 && Random.Shared.Next(100) < cardChance))
                    {
                        using (OutPacket cardPkt = new OutPacket("GrGetBokbulBokSlotChanger"))
                        {
                            p.Session.Client.Send(cardPkt);
                        }
                        Log.Debug($"[RP] 房间 {room.RoomId} {p.Nickname} 抽到道具换位卡（{(rpGood ? "好运" : "霉运")}概率 {cardChance}%）");
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"[RP] 房间 {room.RoomId} 发道具卡失败 {p.Nickname}: {ex.Message}");
                }
            }

            p.Session.Client.Send(oPacket);
        }
    }

    /// <summary>
    /// 下发迷你道具赛的「本局道具清单」（GrItemMiniSessionDataPacket）。
    ///
    /// 布局按官服抓包还原（payload，不含包 ID）：
    ///   [string 房间名]
    ///   [4B 0][4B 0x733][2B 0][1B 8][4B ?][7B ?]      ← 后 11 字节官服每玩家不同，暂时发 0
    ///   [4B 数量=5][5 × 2B 道具 id]
    ///   [22B 固定尾部]
    /// </summary>
    internal static void SendMiniSession(SessionGroup Parent, GameRoom room)
    {
        using (OutPacket o = new OutPacket("GrItemMiniSessionDataPacket"))
        {
            o.WriteString(room.RoomName ?? string.Empty);
            // 头部第 2 个字段区分变体：0x733=组队地板赛，0x732=个人加速赛
            string header = room.MiniAccelMode
                ? "00 00 00 00 32 07 00 00 00 00 08 00 00 00 00 00 00 00 00 00 00 00"
                : "00 00 00 00 33 07 00 00 00 00 08 00 00 00 00 00 00 00 00 00 00 00";
            o.WriteHexString(header);
            o.WriteInt(5);
            if (room.MiniAccelMode)
            {
                o.WriteShort(6);    // 加速器
                o.WriteShort(31);   // 超级加速器
                o.WriteShort(18);   // 超级盾牌
                o.WriteShort(5);    // 磁铁
                o.WriteShort(24);   // 警灯
                // 个人加速赛尾部（0x594）
                o.WriteHexString("03 00 00 00 03 00 94 05 00 00 15 00 0b 00 00 00 34 00 01 00 00 00");
            }
            else
            {
                o.WriteShort(8);    // 香蕉
                o.WriteShort(25);   // 力场
                o.WriteShort(18);   // 超级盾牌
                o.WriteShort(11);   // 天使
                o.WriteShort(113);  // 路障
                // 组队地板赛尾部（0x379）
                o.WriteHexString("03 00 00 00 03 00 79 03 00 00 15 00 0b 00 00 00 34 00 01 00 00 00");
            }
            Parent.Client.Send(o);
        }
        Log.Info($"[Mini] 已下发迷你道具清单（{(room.MiniAccelMode ? "个人加速赛" : "组队地板赛")}）→ {Parent.Client.Nickname}");
    }

    internal static void GrSessionDataPacket(SessionGroup Parent, string Nickname)
    {
        using (OutPacket oPacket = new OutPacket("GrSessionDataPacket"))
        {
            GrSessionDataPacket(Nickname, oPacket);
            Parent.Client.Send(oPacket);
        }
    }

    static void GrSessionDataPacket(string Nickname, OutPacket outPacket)
    {
        int roomId = RoomManager.TryGetRoomId(Nickname);
        var room = RoomManager.GetRoom(roomId);
        if (room == null)
        {
            Log.Info($"GetRoom Failed, roomId = {roomId}");
            return;
        }
        outPacket.WriteString(room.RoomName);
        outPacket.WriteString(room.LockPwd);
        outPacket.WriteByte(room.ModeByte);
        outPacket.WriteByte(room.SpeedType); //7
        outPacket.WriteInt(0);
        // 官服实测（个人夺旗抓包）：这里是 0x08 + 4 字节 seed（房号相关），不是 0；
        // 写 0 会让客户端读错随机选项（显示成"极难随机"），也可能导致开局异常。
        if (GameModes.IsFlagMode(room.GameType))
        {
            outPacket.WriteByte(8);
            outPacket.WriteInt(unchecked((int)(room.RoomId * 2654435761u)));
        }
        else
        {
            outPacket.WriteByte(0);
            outPacket.WriteInt(0);
        }
        outPacket.WriteBytes(new byte[7]);
    }

    internal static void ChJoinRoomReplyPacket(SessionGroup Parent, int roomId, String pwd)
    {
        // 1-无法进入房间；2-房间已满；3-密码错误；4-匹配失败；5-创建新房间
        var room = RoomManager.GetRoom(roomId);

        // 观战身份（590 观战者 / 718 观战者超级房主）不校验房间密码：
        // 观战客户端入口不会弹密码框，固定发送空串；若仍走密码校验必然回 3（密码错误），
        // 表现为“进加密房直接提示密码错误、且永远没有输入密码的机会”。
        uint joinerPmap = ProfileService.GetProfileConfig(Parent.Client.Nickname)?.Rider?.pmap ?? 0;
        bool isObserverJoin = joinerPmap == 590 || joinerPmap == 718;
        // 先占用可能存在的邀请资格，防止同一邀请被并发请求重复使用；入座失败时由 using 释放。
        using var invitation = room == null ? null
            : RoomInvitationStore.TryAcquire(Parent.UserNo, room.RoomId, room, Environment.TickCount64);

        if (room == null || room.Started)
        {
            using (OutPacket outPacket = new OutPacket("ChJoinRoomReplyPacket"))
            {
                outPacket.WriteByte(1);
                outPacket.WriteByte(0);
                outPacket.WriteByte(0);
                outPacket.WriteEncByte(0);
                outPacket.WriteBytes(new byte[5]);
                Parent.Client.Send(outPacket);
            }
            return;
        }
        else if (!isObserverJoin && !string.IsNullOrEmpty(room.LockPwd) && pwd != room.LockPwd)
        {
            if (invitation == null)
            {
                using (OutPacket outPacket = new OutPacket("ChJoinRoomReplyPacket"))
                {
                    outPacket.WriteByte(3);
                    outPacket.WriteByte(0);
                    outPacket.WriteByte(0);
                    outPacket.WriteEncByte(room.ModeByte);
                    outPacket.WriteBytes(new byte[5]);
                    Parent.Client.Send(outPacket);
                }
                return;
            }
        }

        int playerCount = room.GetPlayerCount();
        byte slot = room.DuoTeam
            ? RoomManager.AddDuoPlayer(roomId, Parent.Client.Nickname, 2, Parent)
            : RoomManager.AddPlayer(roomId, Parent.Client.Nickname, 0, 2, Parent);
        Player player = RoomManager.GetPlayer(roomId, Parent.UserNo);
        if (slot == 255 || player == null)
        {
            using (OutPacket outPacket = new OutPacket("ChJoinRoomReplyPacket"))
            {
                outPacket.WriteByte(2);
                outPacket.WriteByte(0);
                outPacket.WriteByte(0);
                outPacket.WriteEncByte(room.ModeByte);
                outPacket.WriteBytes(new byte[5]);
                Parent.Client.Send(outPacket);
            }
            return;
        }

        // 已经成功入座：邀请只能消费一次。即使本次走的是正确密码，也清除可能存在的旧邀请；
        // 入座失败的分支在上面已经返回，using 会释放占用，邀请在到期前仍可重试。
        RoomInvitationStore.RevokeUser(Parent.UserNo);
        if (invitation != null)
        {
            Log.Info($"[Invite] {Parent.Client.Nickname} 凭有效邀请加入房间 {roomId}（邀请人 UserNo={invitation.InviterUserNo}）");
        }

        if (room.DuoTeam)
        {
            uint pmapDuo = ProfileService.GetProfileConfig(Parent.Client.Nickname)?.Rider?.pmap ?? 0;
            if (pmapDuo == 718 || (playerCount < 1 && room.RoomMaster < 8))
            {
                room.RoomMaster = player.ID;
                if (player.PlayerType != 4)
                {
                    player.PlayerType = GameRoom.PlayerTypeRoomMaster;
                }
            }
            using (OutPacket outPacket = new OutPacket("ChJoinRoomReplyPacket"))
            {
                outPacket.WriteByte(0);
                outPacket.WriteByte(1);
                outPacket.WriteByte((byte)(room.DuoTeam ? 4 : 2));
                outPacket.WriteEncByte(room.ModeByte);
                outPacket.WriteBytes(new byte[5]);
                Parent.Client.Send(outPacket);
            }
            return;
        }
        else if (GameModes.IsTeamGameType(room.GameType) || GameModes.IsChallenger(room.GameType))
        {
            uint pmap = ProfileService.GetProfileConfig(Parent.Client.Nickname)?.Rider?.pmap ?? 0;
            if (pmap == 718 || (playerCount < 1 && room.RoomMaster < 8))
            {
                room.RoomMaster = player.ID;
                if (player.PlayerType != 4)
                {
                    player.PlayerType = GameRoom.PlayerTypeRoomMaster;
                }
            }
            if (GameModes.IsChallenger(room.GameType))
            {
                // 挑战者模式：所有人同队（蓝队 2），落 0~3 号格
                player.Team = 2;
                using (OutPacket outPacket = new OutPacket("ChJoinRoomReplyPacket"))
                {
                    outPacket.WriteByte(0);
                    outPacket.WriteByte(2);
                    outPacket.WriteByte(2);
                    outPacket.WriteEncByte(room.ModeByte);
                    outPacket.WriteBytes(new byte[5]);
                    Parent.Client.Send(outPacket);
                }
                return;
            }
            if (slot < 4)
            {
                player.Team = 2;
                using (OutPacket outPacket = new OutPacket("ChJoinRoomReplyPacket"))
                {
                    outPacket.WriteByte(0);
                    outPacket.WriteByte(player.Team); // 抓包：该字节为入座队伍
                    outPacket.WriteByte(2);
                    outPacket.WriteEncByte(room.ModeByte);
                    outPacket.WriteBytes(new byte[5]);
                    Parent.Client.Send(outPacket);
                }
                return;
            }
            else if (slot > 3 && slot < 8)
            {
                player.Team = 1;
                using (OutPacket outPacket = new OutPacket("ChJoinRoomReplyPacket"))
                {
                    outPacket.WriteByte(0);
                    outPacket.WriteByte(player.Team); // 抓包：该字节为入座队伍
                    outPacket.WriteByte(2);
                    outPacket.WriteEncByte(room.ModeByte);
                    outPacket.WriteBytes(new byte[5]);
                    Parent.Client.Send(outPacket);
                }
                return;
            }
            else
            {
                using (OutPacket outPacket = new OutPacket("ChJoinRoomReplyPacket"))
                {
                    outPacket.WriteByte(1);
                    outPacket.WriteByte(0);
                    outPacket.WriteByte(0);
                    outPacket.WriteEncByte(room.ModeByte);
                    outPacket.WriteBytes(new byte[5]);
                    Parent.Client.Send(outPacket);
                }
                return;
            }
        }
        else
        {
            uint pmap = ProfileService.GetProfileConfig(Parent.Client.Nickname)?.Rider?.pmap ?? 0;
            if (pmap == 718 || (playerCount < 1 && room.RoomMaster < 8))
            {
                room.RoomMaster = player.ID;
                if (player.PlayerType != 4)
                {
                    player.PlayerType = GameRoom.PlayerTypeRoomMaster;
                }
            }
            using (OutPacket outPacket = new OutPacket("ChJoinRoomReplyPacket"))
            {
                outPacket.WriteByte(0);
                outPacket.WriteByte(1);
                outPacket.WriteByte(8);
                outPacket.WriteEncByte(room.ModeByte);
                outPacket.WriteBytes(new byte[5]);
                Parent.Client.Send(outPacket);
            }
        }
    }

    public static void BroadCast(int roomId, OutPacket outPacket, string Self = "", byte team = 0)
        => BroadCast(roomId, outPacket, PlayerIdentity.FindCurrent(Self), team);

    internal static void BroadCast(int roomId, OutPacket outPacket, uint exceptUserNo, byte team = 0)
    {
        var room = RoomManager.GetRoom(roomId);
        if (room == null)
        {
            return;
        }

        foreach (RoomMember member in room.ObIDs)
        {
            if (member is Player p)
            {
                if (exceptUserNo != p.UserNo)
                {
                    try
                    {
                        p.Session?.Client?.Send(outPacket);
                    }
                    catch (Exception ex)
                    {
                        Log.Info($"BroadCast OB Send Error [{p.Nickname}]: {ex.Message}");
                    }
                }
            }
        }

        foreach (RoomMember member in room._slots)
        {
            if (member is Player p)
            {
                if (exceptUserNo != p.UserNo)
                {
                    if (team == 0)
                    {
                        try
                        {
                            p.Session?.Client?.Send(outPacket);
                        }
                        catch (Exception ex)
                        {
                            Log.Info($"BroadCast Send Error [{p.Nickname}]: {ex.Message}");
                        }
                    }
                    else if (p.Team == team)
                    {
                        try
                        {
                            p.Session?.Client?.Send(outPacket);
                        }
                        catch (Exception ex)
                        {
                            Log.Info($"BroadCast TeamSend Error [{p.Nickname}]: {ex.Message}");
                        }
                    }
                }
            }
        }
    }

    // 添加指定数量的 Ai
    /// <summary>
    /// 从建房包里读出房间人数。
    ///
    /// 结构解析结果：人数固定位于**包尾第 85 个字节**（raw.Length - 85）。
    /// 实测 2/4/6/8 人房、个人/组队、不同房间名长度都成立（115 字节包 offset=30、113 字节包 offset=28）。
    /// 保留旧的标记扫描作为兜底，两者都失败才回退 8。
    /// </summary>
    /// <summary>
    /// 解析 ChGetRoomListRequestPacket（GetRawBuffer 带 4 字节包头，字段紧随其后）。
    ///
    /// 字段顺序在不同客户端上并不统一，「[页码 int][模式 ushort]」和「[模式 ushort][页码 int]」都存在。
    /// 若把模式号当成页码，就会 Skip(模式号 * 10) 把整页数据跳过去 ——
    /// 表现为房间列表永远空白、别人建的房"看不到"。这里两种解释都试，取合理的那个。
    /// </summary>
    internal static void ParseRoomListRequest(byte[] raw, out int page, out int gameType)
    {
        page = 0;
        gameType = -1;
        if (raw == null || raw.Length < 6)
        {
            return;
        }

        int offset = 4; // 跳过包头
        int avail = raw.Length - offset;
        if (avail <= 0)
        {
            return;
        }

        if (avail >= 6)
        {
            int pageFirst = BitConverter.ToInt32(raw, offset);
            int modeLast = BitConverter.ToUInt16(raw, offset + 4);
            if (IsPlausiblePage(pageFirst) && IsPlausibleGameType(modeLast))
            {
                page = pageFirst;
                gameType = modeLast;
                return;
            }

            int modeFirst = BitConverter.ToUInt16(raw, offset);
            int pageLast = BitConverter.ToInt32(raw, offset + 2);
            if (IsPlausiblePage(pageLast) && IsPlausibleGameType(modeFirst))
            {
                page = pageLast;
                gameType = modeFirst;
                return;
            }
        }

        // 兜底：按「页码 + 模式」的老结构理解
        if (avail >= 4)
        {
            page = BitConverter.ToInt32(raw, offset);
        }
        if (avail >= 6)
        {
            gameType = BitConverter.ToUInt16(raw, offset + 4);
        }
    }

    /// <summary>
    /// 房间列表里给“还没选图”的房间用的占位赛道 hash（优先取一张真实存在的图）。
    /// </summary>
    internal static uint ListFallbackTrack(byte gameType = 0)
    {
        // 夺旗/死斗房间的列表占位图也要用对应类型的地图，避免客户端按房间模式预览时拿到不匹配的图
        string required = GameModes.TrackGameType(gameType);
        if (required != null)
        {
            foreach (var kv in RandomTrack.TrackList)
            {
                if (RandomTrack.IsTrackOfGameType(kv.Key, required))
                {
                    return kv.Key;
                }
            }
        }
        foreach (var kv in RandomTrack.TrackList)
        {
            return kv.Key;
        }
        return Adler32Helper.GenerateAdler32_UNICODE(RandomTrack.GameTrack, 0);
    }

    static bool IsPlausiblePage(int page) => page >= 0 && page <= 1000;

    /// <summary>合法模式号：1~99（含双人组队 67/68）；0 与超大值都视为解析错位。</summary>
    static bool IsPlausibleGameType(int gameType) => gameType > 0 && gameType <= 99;

    internal static int ParseMaxPlayers(byte[] raw)
    {
        if (raw == null || raw.Length < 20)
        {
            return 8;
        }

        // 双人模式：7C 70 89 <人数>（优先，避免被后面的通用偏移误判成 8）
        for (int i = 0; i + 3 < raw.Length; i++)
        {
            if (raw[i] == 0x7C && raw[i + 1] == 0x70)
            {
                int off = (raw[i + 2] == 0x89) ? 3 : 2;
                int n = raw[i + off];
                if (n >= 2 && n <= 8)
                {
                    return n;
                }
            }
        }

        // 组队/个人：BA 7C 70 后一字节
        for (int i = 0; i + 4 < raw.Length; i++)
        {
            if (raw[i] == 0xBA && raw[i + 1] == 0x7C && raw[i + 2] == 0x70)
            {
                int n2 = raw[i + 4];
                if (n2 >= 2 && n2 <= 8)
                {
                    return n2;
                }
            }
        }

        // 通用兜底
        if (raw.Length >= 90)
        {
            int value = raw[raw.Length - 85];
            if (value >= 2 && value <= 8) return value;
        }
        return 8;
    }

    /// <summary>
    /// 按房间人数锁定多余席位：
    /// 个人赛锁掉超出人数的格子；组队赛每排 4 格，按每队人数逐排锁尾部的格子
    /// （客户端会按镜像关系展示，锁一侧对面同步显示）。
    /// </summary>
    internal static void ApplyRoomSize(GameRoom room, int maxPlayers)
    {
        if (room == null)
        {
            return;
        }
        // 双人组队：按「队伍=一列（上主下副）」整列关闭，而不是按 slot%4 的组队规则
        if (room.DuoTeam)
        {
            int teams = room.DuoTeamCount;
            for (int team = teams + 1; team <= 4; team++)
            {
                int top = GameRoom.DuoTopSlots[team - 1];
                int bottom = GameRoom.DuoBottomSlots[team - 1];
                if (room._slots[top] == null && room._IDs[top] == null) room.AddClose((byte)top, top);
                if (room._slots[bottom] == null && room._IDs[bottom] == null) room.AddClose((byte)bottom, bottom);
            }
            GrSlotDataPacket(room.RoomId);
            return;
        }

        // 挑战者模式：4 人同队，真人坐 0~3 号格、队伍号 2（见 GameModes.DefaultTeam）。
        // 官服抓包（模式 17）里槽位包的 closeCount 恒为 0、没有任何 Close 成员，
        // 4~7 号格是留给客户端按所选战队渲染的对面 AI，所以这里不锁格；
        // 人数上限由「0~3 号格只有 4 个」自然限制（第 5 个人 TryAddPlayer 直接失败）。
        if (GameModes.IsChallenger(room.GameType))
        {
            GrSlotDataPacket(room.RoomId);
            return;
        }

        bool teamMode = GameModes.IsTeamGameType(room.GameType);
        int perSide = Math.Max(1, maxPlayers / 4 + (maxPlayers % 4 == 0 ? 0 : 0));
        // 组队赛：每队人数 = maxPlayers/2（2/4/6/8 都是偶数），每排 4 格
        int columnLimit = teamMode ? Math.Max(1, maxPlayers / 2) : maxPlayers;

        for (byte slot = 0; slot < 8; slot++)
        {
            int column = slot % 4;
            bool closed = teamMode ? column >= columnLimit : slot >= maxPlayers;
            if (closed)
            {
                // 必须同时建立 Close 成员（_slots/_IDs），只改 CloseSlotIds 会让客户端槽位数据不一致 → 黑屏
                room.AddClose(slot, slot);
            }
        }
        GrSlotDataPacket(room.RoomId);
    }

    internal static void AddAis(GameRoom room, int count, byte randomTrackGameType)
    {
        if (room == null || count <= 0)
        {
            return;
        }
        // 双人模式没有 AI
        if (room.DuoTeam)
        {
            return;
        }
        // RP 赛同样没有 AI（和双人赛一致：进去是纯玩家对局）
        if (room.IsRpRoom || GameModes.IsRpMode(room.GameType) || GameModes.IsCrossover(room.GameType))
        {
            Log.Debug($"[Room] 房间 {room.RoomId} 是 RP 房，跳过添加 {count} 个 AI");
            return;
        }
        // 迷你道具赛（子频道 51 / 房名含「地板赛」）也不生成 AI
        if (room.MiniItemMode || room.MiniAccelMode)
        {
            Log.Info($"[Room] 房间 {room.RoomId} 是迷你道具赛，跳过添加 {count} 个 AI");
            return;
        }
        // 挑战赛（模式 17）：对面 4 名 AI 完全由客户端按所选战队的 aiCampaign 数据渲染，
        // 官服槽位包里只有真人玩家块、一个 AI 块都没有。服务端再补 AI 反而会在
        // 对面格子里多画一份（实测会多出一个 AI 车手），所以挑战赛不生成服务端 AI。
        if (GameModes.IsChallenger(room.GameType))
        {
            Log.Debug($"[Room] 房间 {room.RoomId} 是挑战赛，跳过添加 {count} 个 AI（对面 AI 由客户端渲染）");
            return;
        }
        var selector = new DictionaryRandomSelector();
        // 要补的 AI 数量与角色/卡丁车字典容量无关：字典可能只有 6 个角色，
        // 而 ai=8 建房要补 7 个 AI。字典不够时必须跨轮重复抽取，
        // 否则只会加出 min(count, 字典数) 个（表现为“AI 数量少一个”）。
        int want = Math.Min(count, 8);
        var charPool = aiCharacterDict.Keys.ToList();
        if (charPool.Count == 0)
        {
            Log.Warn($"[Room] 无可用 AI 角色，跳过添加 {count} 个 AI");
            return;
        }
        var rng = new Random();
        List<short> randomCharIds = new List<short>(want);
        while (randomCharIds.Count < want)
        {
            foreach (short id in charPool.OrderBy(_ => rng.Next()))
            {
                randomCharIds.Add(id);
                if (randomCharIds.Count >= want)
                {
                    break;
                }
            }
        }
        List<short> kartPool;
        if (randomTrackGameType == 0)
        {
            kartPool = selector.GetRandomKartIds(aiKartDict, want, true, false);
        }
        else if (randomTrackGameType == 1)
        {
            kartPool = selector.GetRandomKartIds(aiKartDict, want, false, true);
        }
        else
        {
            kartPool = new List<short>();
        }
        // 可用卡丁车不足时同样跨轮重复；一辆都没有时用 0（默认车）
        List<short> randomKartIds = new List<short>(want);
        while (kartPool.Count > 0 && randomKartIds.Count < want)
        {
            foreach (short id in kartPool.OrderBy(_ => rng.Next()))
            {
                randomKartIds.Add(id);
                if (randomKartIds.Count >= want)
                {
                    break;
                }
            }
        }
        int aiCount = 0;
        int redCount = room.GetTeamMemberCount(1);
        int blueCount = room.GetTeamMemberCount(2);
        for (int i = 0; i < randomCharIds.Count && aiCount < count; i++)
        {
            short targetCharId = randomCharIds[i];
            // 卡丁车数量可能少于角色数量：不足时用 0（默认/随机车），不能按下标硬取
            short targetKartId = i < randomKartIds.Count ? randomKartIds[i] : (short)0;
            if (aiCharacterDict.TryGetValue(targetCharId, out var targetChar))
            {
                short? ridIndex = selector.GetRandomRidIndex(targetChar);
                short? balloonId = 0;
                short? headbandId = 0;
                short? goggleId = 0;
                if (randomTrackGameType == 1)
                {
                    balloonId = selector.GetRandomAccessoryId(targetChar.Balloons);
                    headbandId = selector.GetRandomAccessoryId(targetChar.Headbands);
                    goggleId = selector.GetRandomAccessoryId(targetChar.Goggles);
                }
                // 按当前红蓝人数均衡分配（原来固定前 4 个蓝、后 4 个红，
                // 少于 4 个 AI 时会全在蓝方）。
                // 注意：个人赛建房时房主是 AddPlayer(team:0)，不属于任何一队，
                // GetTeamMemberCount(2) 为 0 会一直往 0-3 槽塞；该区被房主+3 个 AI 占满后
                // TrySetAi 返回 255，结果 7 个 AI 只加了 6 个。这里以实际空槽为准。
                int freeBlue = 0;
                for (int s = 0; s < 4; s++)
                {
                    if (room._slots[s] == null)
                    {
                        freeBlue++;
                    }
                }
                int freeRed = 0;
                for (int s = 4; s < 8; s++)
                {
                    if (room._slots[s] == null)
                    {
                        freeRed++;
                    }
                }
                if (freeBlue == 0 && freeRed == 0)
                {
                    break; // 房间已满
                }
                byte team = freeBlue == 0 ? (byte)1
                          : freeRed == 0 ? (byte)2
                          : (blueCount <= redCount ? (byte)2 : (byte)1);
                if (team == 2) { blueCount++; } else { redCount++; }
                Ai ai = new Ai
                {
                    Character = targetCharId,
                    Rid = ridIndex ?? 0,
                    Kart = targetKartId,
                    Balloon = balloonId ?? 0,
                    HeadBand = headbandId ?? 0,
                    Goggle = goggleId ?? 0,
                    Team = team
                };
                byte slot = room.TrySetAi(ai, team);
                if (slot == 255)
                {
                    // 均衡计算与槽位分区不一致时（房主 team=0 / 双人组队）兜底换另一队
                    slot = room.TrySetAi(ai, team == 2 ? (byte)1 : (byte)2);
                }
                if (slot != 255)
                {
                    aiCount++;
                }
                if (aiCount == count)
                {
                    break;
                }
            }
        }
        Log.Debug($"[Room] AI 添加完成：请求 {count}，实际 {aiCount}，角色池 {charPool.Count}，车池 {kartPool.Count}");
    }

    internal static void AddAi(SessionGroup Parent, int roomId, int ID)
    {
        var room = RoomManager.GetRoom(roomId);
        if (room == null)
        {
            Log.Info($"GetRoom Failed, roomId = {roomId}");
            return;
        }
        // RP 赛不允许加 AI
        if (room.IsRpRoom || GameModes.IsRpMode(room.GameType) || GameModes.IsCrossover(room.GameType))
        {
            Log.Debug($"[Room] 房间 {room.RoomId} 是 RP 房，忽略添加 AI 请求");
            return;
        }
        // 迷你道具赛不允许加 AI
        if (room.MiniItemMode || room.MiniAccelMode)
        {
            Log.Info($"[Room] 房间 {room.RoomId} 是迷你道具赛，忽略添加 AI 请求");
            return;
        }
        var selector = new DictionaryRandomSelector();
        List<short> randomCharIds = selector.GetRandomCharacterIds(aiCharacterDict, 2);
        if (randomCharIds.Count == 0)
        {
            Log.Warn("[Room] 无可用 AI 角色，跳过添加 AI");
            return;
        }
        List<short> randomKartIds = new List<short>();
        if (room.RandomTrackGameType == 0)
        {
            randomKartIds = selector.GetRandomKartIds(aiKartDict, 2, true, false);
        }
        else if (room.RandomTrackGameType == 1)
        {
            randomKartIds = selector.GetRandomKartIds(aiKartDict, 2, false, true);
        }
        if (room.IsTeamMode || GameModes.IsChallenger(room.GameType))
        {
            var Ais = new List<Ai>();
            for (int i = 0; i < 2 && i < randomCharIds.Count; i++)
            {
                short targetCharId = randomCharIds[i];
                // 卡丁车筛选后可能为空：不足时用 0，不能按下标硬取
                short targetKartId = i < randomKartIds.Count ? randomKartIds[i] : (short)0;
                if (aiCharacterDict.TryGetValue(targetCharId, out var targetChar))
                {
                    short? ridIndex = selector.GetRandomRidIndex(targetChar);
                    short? balloonId = 0;
                    short? headbandId = 0;
                    short? goggleId = 0;
                    if (room.RandomTrackGameType == 1)
                    {
                        balloonId = selector.GetRandomAccessoryId(targetChar.Balloons);
                        headbandId = selector.GetRandomAccessoryId(targetChar.Headbands);
                        goggleId = selector.GetRandomAccessoryId(targetChar.Goggles);
                    }
                    Ais.Add(new Ai
                    {
                        Character = targetCharId,
                        Rid = ridIndex ?? 0,
                        Kart = targetKartId,
                        Balloon = balloonId ?? 0,
                        HeadBand = headbandId ?? 0,
                        Goggle = goggleId ?? 0
                    });
                }
            }
            if (Ais.Count < 2)
            {
                // 角色字典不足 2 个时无法凑齐组队 AI，直接放弃，避免 Ais[1] 越界
                Log.Warn($"[Room] AI 角色不足（{Ais.Count}/2），跳过组队 AI 添加");
                return;
            }
            byte slot0 = room.TrySetAi(Ais[0], (byte)2);
            byte slot1 = room.TrySetAi(Ais[1], (byte)1);
            if (slot0 != 255 && slot1 != 255)
            {
                var ai0 = RoomManager.TryGetSlotDetail(roomId, slot0) as Ai;
                var ai1 = RoomManager.TryGetSlotDetail(roomId, slot1) as Ai;
                using (OutPacket oPacket = new OutPacket("GrSlotDataBasicAi"))
                {
                    oPacket.WriteInt(0);
                    oPacket.WriteByte(2);
                    oPacket.WriteInt(ai0.ID);
                    oPacket.WriteShort(ai0.Character);
                    oPacket.WriteShort(ai0.Rid);
                    oPacket.WriteShort(ai0.Kart);
                    oPacket.WriteShort(ai0.Balloon);
                    oPacket.WriteShort(ai0.HeadBand);
                    oPacket.WriteShort(ai0.Goggle);
                    oPacket.WriteByte(ai0.Team);
                    oPacket.WriteInt(ai1.ID);
                    oPacket.WriteShort(ai1.Character);
                    oPacket.WriteShort(ai1.Rid);
                    oPacket.WriteShort(ai1.Kart);
                    oPacket.WriteShort(ai1.Balloon);
                    oPacket.WriteShort(ai1.HeadBand);
                    oPacket.WriteShort(ai1.Goggle);
                    oPacket.WriteByte(ai1.Team);
                    Position(roomId, oPacket);
                    BroadCast(roomId, oPacket);
                }
            }
        }
        else
        {
            short targetCharId = randomCharIds[0];
            short targetKartId = randomKartIds.Count > 0 ? randomKartIds[0] : (short)0;
            if (aiCharacterDict.TryGetValue(targetCharId, out var targetChar))
            {
                short? ridIndex = selector.GetRandomRidIndex(targetChar);
                short? balloonId = 0;
                short? headbandId = 0;
                short? goggleId = 0;
                if (room.RandomTrackGameType == 1)
                {
                    balloonId = selector.GetRandomAccessoryId(targetChar.Balloons);
                    headbandId = selector.GetRandomAccessoryId(targetChar.Headbands);
                    goggleId = selector.GetRandomAccessoryId(targetChar.Goggles);
                }
                byte slot2 = room.TrySetAi(new Ai
                {
                    Character = targetCharId,
                    Rid = ridIndex ?? 0,
                    Kart = targetKartId,
                    Balloon = balloonId ?? 0,
                    HeadBand = headbandId ?? 0,
                    Goggle = goggleId ?? 0,
                    Team = 0
                }, 0);
                if (slot2 != 255)
                {
                    var ai2 = RoomManager.TryGetSlotDetail(roomId, slot2) as Ai;
                    using (OutPacket oPacket = new OutPacket("GrSlotDataBasicAi"))
                    {
                        oPacket.WriteInt(0);
                        oPacket.WriteByte(1);
                        oPacket.WriteInt(ai2.ID);
                        oPacket.WriteShort(ai2.Character);
                        oPacket.WriteShort(ai2.Rid);
                        oPacket.WriteShort(ai2.Kart);
                        oPacket.WriteShort(ai2.Balloon);
                        oPacket.WriteShort(ai2.HeadBand);
                        oPacket.WriteShort(ai2.Goggle);
                        oPacket.WriteByte(0);
                        Position(roomId, oPacket);
                        BroadCast(roomId, oPacket);
                    }
                }
            }
        }
    }

    internal static void Position(int roomId, OutPacket outPacket)
    {
        var room = RoomManager.GetRoom(roomId);
        if (room == null)
        {
            return;
        }
        foreach (RoomMember member in room._slots)
        {
            if (member is Player player)
            {
                outPacket.WriteInt(player.ID);
            }
            else if (member is Ai ai)
            {
                outPacket.WriteInt(ai.ID);
            }
            else
            {
                outPacket.WriteHexString("FFFFFFFF");
            }
        }
    }

    internal static void BroadcastSlotState(int roomId)
    {
        GrSlotStatePacket(roomId);
    }

    internal static void GrSlotStatePacket(int roomId)
    {
        var room = RoomManager.GetRoom(roomId);
        if (room == null)
        {
            return;
        }
        using (OutPacket oPacket = new OutPacket("GrSlotStatePacket"))
        {
            foreach (RoomMember member in room._IDs)
            {
                if (member is Player player)
                {
                    // 6 = out（掉线未离开槽位）
                    oPacket.WriteInt(player.PlayerType);
                }
                else if (member is Ai ai)
                {
                    oPacket.WriteInt(7);
                }
                else
                {
                    oPacket.WriteInt(0);
                }
            }
            oPacket.WriteBytes(new byte[32]);
            BroadCast(roomId, oPacket);
        }
    }

    /// <summary>双人胜队：总分最高；并列取第一名所在队伍</summary>
    static byte GetDuoWinnerTeam(Dictionary<byte, int> teamScores, byte firstTeam)
    {
        if (teamScores.Count == 0) return firstTeam;
        byte winner = teamScores.OrderByDescending(kv => kv.Value)
                                .ThenBy(kv => kv.Key == firstTeam ? 0 : 1)
                                .ThenBy(kv => kv.Key)
                                .First().Key;
        return winner;
    }

    /// <summary>夺旗赛/死斗的胜方队伍；平局返回 0。</summary>
    internal static byte WinnerTeam(GameRoom room)
    {
        if (GameModes.IsTeamFlagMode(room.GameType))
        {
            if (room.RedFlagScore == room.BlueFlagScore) return 0;
            return (byte)(room.RedFlagScore > room.BlueFlagScore ? 1 : 2);
        }
        if (room.GameType == GameModes.DeathMatchTeam)
        {
            if (room.DeathMatchRedScore == room.DeathMatchBlueScore) return 0;
            return (byte)(room.DeathMatchRedScore > room.DeathMatchBlueScore ? 1 : 2);
        }
        return 0;
    }

    /// <summary>
    /// 结算记录 +15 的 short：普通组队写队伍数 2，夺旗赛写正赛总夺旗数（抓包 3:1 → 4），
    /// 死斗/挑战者/个人写 0（均与官方抓包一致）。
    /// </summary>
    static short ResultTeamField(GameRoom room)
    {
        if (GameModes.IsTeamFlagMode(room.GameType))
        {
            return (short)Math.Max(0, room.FlagRegulationTotal);
        }
        if (GameModes.IsTeamSpeed(room.GameType) || GameModes.IsTeamItem(room.GameType))
        {
            return 2;   // 组队模式（含 RP）：结算包写队伍数，客户端据此画领奖台
        }
        return 0;
    }

    /// <summary>
    /// 夺旗赛胜队优先，再按个人积分降序；团队死斗按个人坠落次数升序，同分同名次。
    /// </summary>
    static Dictionary<int, int> BuildModeRanking(GameRoom room, RoomMember[] members)
    {
        var list = new List<(int Id, int Score, byte Team, int Slot)>();
        foreach (RoomMember member in members)
        {
            if (member is Player p)
            {
                list.Add((p.ID, room.ModeScore(p.ID), p.Team, p.SlotId));
            }
            else if (member is Ai a)
            {
                list.Add((a.ID, room.ModeScore(a.ID), a.Team, a.SlotId));
            }
        }

        bool deathMatch = room.GameType == GameModes.DeathMatchTeam;
        bool teamScored = GameModes.IsTeamFlagMode(room.GameType);
        byte winningTeam = WinnerTeam(room);
        list.Sort((left, right) =>
        {
            if (teamScored && winningTeam != 0)
            {
                int leftWin = left.Team == winningTeam ? 1 : 0;
                int rightWin = right.Team == winningTeam ? 1 : 0;
                if (leftWin != rightWin)
                {
                    return rightWin - leftWin;
                }
            }
            if (left.Score != right.Score)
            {
                return deathMatch ? left.Score.CompareTo(right.Score) : right.Score.CompareTo(left.Score);
            }
            return left.Slot - right.Slot;
        });

        var ranking = new Dictionary<int, int>();
        int rank = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if (!deathMatch || i == 0 || list[i].Score != list[i - 1].Score)
            {
                rank = i;
            }
            ranking[list[i].Id] = rank;
        }
        return ranking;
    }

    static CampaignRoundResult GameResultPacket(GameRoom room, RoomMember[] members, Dictionary<int, uint> timeData,
        int startedPlayerCount, uint playedTrack)
    {
        int playerCount = 0;
        int aiCount = 0;
        foreach (RoomMember member in members)
        {
            if (member is Player p1)
            {
                playerCount++;
                if (!timeData.ContainsKey(p1.ID))
                {
                    timeData[p1.ID] = uint.MaxValue;
                }
            }
            else if (member is Ai a1)
            {
                aiCount++;
                if (!timeData.ContainsKey(a1.ID))
                {
                    timeData[a1.ID] = uint.MaxValue;
                }
            }
        }

        bool challenger = GameModes.IsChallenger(room.GameType);
        // 挑战赛 AI 不在 _IDs 里；它们从 4 号开始，数量由开局时的真人数决定。
        // 结算只取本局参赛 ID，避免把其它上报混进排名。
        int campaignPlayerCount = startedPlayerCount > 0 ? startedPlayerCount : playerCount;
        int campaignAi = challenger && aiCount == 0 ? Math.Min(campaignPlayerCount, 4) : 0;
        CampaignRoundResult campaign = null;
        if (challenger)
        {
            var playerIds = members.OfType<Player>().Select(p => p.ID);
            var aiIds = members.OfType<Ai>().Select(a => a.ID).Concat(Enumerable.Range(4, campaignAi));
            campaign = CampaignRoundResult.Build(playerIds, aiIds, timeData, room.CampaignRound, campaignPlayerCount);
            timeData = campaign.Times;
        }

        bool scoreMode = GameModes.IsScoreMode(room.GameType);
        if (scoreMode)
        {
            // 夺旗赛/死斗没有冲线时间：结算时间统一写正赛时长（抓包：180000 / 150000）
            uint modeTime = (uint)Math.Max(0, GameModes.RaceDurationMs(room.GameType));
            foreach (RoomMember member in members)
            {
                if (member is Player p0)
                {
                    timeData[p0.ID] = modeTime;
                }
                else if (member is Ai a0)
                {
                    timeData[a0.ID] = modeTime;
                }
            }
        }

        // 个人夺旗：结算前把「还拿在手上、没掉落」的持旗时长补进个人积分，
        // 否则一直持旗到终场（或中途直接结束）的人拿到 0，结算「占领时间」就是空。
        room.FlushFlagHoldTime();

        Dictionary<int, int> ranking = campaign?.Ranking ?? (scoreMode
            ? BuildModeRanking(room, members)
            : GetAllRanks(timeData));
        room.Ranking.Clear();
        foreach (var pair in ranking)
        {
            room.Ranking[pair.Key] = pair.Value;
        }

        int firstId = ranking.Count == 0 ? -1 : ranking.First(kv => kv.Value == 0).Key;
        byte firstTeam = 0;
        if (firstId >= 0 && firstId < members.Length && members[firstId] is Player p2)
        {
            firstTeam = p2.Team;
        }
        else if (firstId >= 0 && firstId < members.Length && members[firstId] is Ai a2)
        {
            firstTeam = a2.Team;
        }
        Log.Info($"第一名 ID: {firstId} Team: {firstTeam}");

        int redTeam = 0;
        int blueTeam = 0;
        Dictionary<byte, int> teamScores = new Dictionary<byte, int>();
        foreach (RoomMember member in members)
        {
            if (member is Player p3)
            {
                if (p3.Team == 2 && timeData[p3.ID] != uint.MaxValue)
                {
                    blueTeam += teamPoints[ranking[p3.ID]];
                }
                else if (p3.Team == 1 && timeData[p3.ID] != uint.MaxValue)
                {
                    redTeam += teamPoints[ranking[p3.ID]];
                }
                if (p3.Team >= 1 && p3.Team <= 4 && timeData[p3.ID] != uint.MaxValue)
                {
                    teamScores.TryGetValue(p3.Team, out int sc0);
                    teamScores[p3.Team] = sc0 + RankPoint(room, ranking[p3.ID]);
                }
            }
            if (member is Ai a3)
            {
                if (a3.Team == 2 && timeData[a3.ID] != uint.MaxValue)
                {
                    blueTeam += teamPoints[ranking[a3.ID]];
                }
                else if (a3.Team == 1 && timeData[a3.ID] != uint.MaxValue)
                {
                    redTeam += teamPoints[ranking[a3.ID]];
                }
                if (a3.Team >= 1 && a3.Team <= 4 && timeData[a3.ID] != uint.MaxValue)
                {
                    teamScores.TryGetValue(a3.Team, out int sc1);
                    teamScores[a3.Team] = sc1 + RankPoint(room, ranking[a3.ID]);
                }
            }
        }

        using (OutPacket outPacket = new OutPacket("GameNextStagePacket"))
        {
            // 官服抓包（死斗）：17 字节 = [4B pid][int 模式号][5 字节 0][4B checksum]
            //   65 07 91 48 | 3A 00 00 00 | 00 00 00 00 00 | 6C 31 E7 25
            // 原来写的是 WriteByte(模式) + 两个 WriteInt()：同样 9 字节 body，但模式号只占 1 字节，
            // 后面整体错位 3 字节，客户端按 [int mode] 读会拿到垃圾值并越界。
            outPacket.WriteInt(room.ModeByte);
            outPacket.WriteBytes(new byte[5]);
            BroadCast(room.RoomId, outPacket);
        }

        byte winnerTeam;
        if (GameModes.IsTeamSpeed(room.GameType))
        {
            if (room.DuoTeam)
            {
                winnerTeam = GetDuoWinnerTeam(teamScores, firstTeam);
            }
            else if (redTeam == blueTeam)
            {
                winnerTeam = firstTeam;
            }
            else
            {
                winnerTeam = (byte)(redTeam > blueTeam ? 1 : 2);
            }
        }
        else if (GameModes.IsTeamItem(room.GameType))
        {
            winnerTeam = firstTeam;
        }
        else if (scoreMode)
        {
            // 团队夺旗按夺旗数、团队死斗按对方坠落数判胜；平局沿用第一名所在队。
            byte winner = WinnerTeam(room);
            winnerTeam = winner != 0 ? winner : firstTeam;
        }
        else if (challenger)
        {
            winnerTeam = campaign.WinnerTeam;
        }
        else
        {
            winnerTeam = 0;
        }

        // 组队竞速/道具（含 RP、双人组队）的「完胜」：胜方全员完赛且包揽所有胜方名次在对手之前。
        // 尾段 34 字节只在完胜时把首字节写 1，其余保持 0，避免照抄官服日志里的未初始化残片导致客户端卡死。
        bool teamRace = GameModes.IsTeamSpeed(room.GameType) || GameModes.IsTeamItem(room.GameType);
        bool perfectWin = teamRace && PerfectWin.IsPerfectWin(members, ranking, timeData, winnerTeam);
        if (perfectWin)
        {
            Log.Info($"[Perfect][完胜] 队伍 {winnerTeam} 全员完赛且全员名次领先对手");
        }

        QuestProgress.RecordRound(room, playedTrack, members, timeData, ranking, startedPlayerCount, winnerTeam);
        // 自动计分：把本局结果交给计分器（个人累计名次分 / 组队累计胜场）
        RoomScore.OnRoundEnd(room, members, ranking, timeData, winnerTeam);

        using (OutPacket outPacket = new OutPacket("GameResultPacket"))
        {
            outPacket.WriteByte(winnerTeam);

            outPacket.WriteInt(playerCount); // player count
            foreach (RoomMember member in members)
            {
                if (member is Player p4)
                {
                    var rawConfig = ProfileService.GetProfileConfig(p4.UserNo);
                    // 档案不完整时用空档案兜底：记录照常写入，仅档案相关字段（装备/俱乐部/奖励）补默认值
                    bool p4Complete = rawConfig?.Rider != null && rawConfig?.RiderItem != null;
                    var p4Config = p4Complete ? rawConfig : new ProfileConfig();
                    if (!p4Complete)
                    {
                        Log.Info($"[GrGameResultPacket] Warning: ProfileConfig incomplete for {p4.Nickname}, using defaults");
                    }

                    outPacket.WriteInt(p4.ID); // player id
                    outPacket.WriteUInt(timeData[p4.ID]);
                    outPacket.WriteByte();
                    // 结算包里带的是「这名玩家本局用的车」。RP 房必须写分配到的车，
                    // 否则写玩家存档里的 Set_Kart（没装备车时是 0）→ 结算/领奖台显示练习用卡丁车。
                    // 挑战赛：官服这里恒写 0xFFFF（-1）。pcapng 三盘 9 条真人记录全是 FFFF，
                    // 说明挑战赛结算界面的车不走这个字段（对面 AI 的车由客户端按 aiCampaign 渲染）。
                    // 挑战赛与个人混战：结算界面的车不走这个字段（官服 8 条全是 0xFFFF）
                    // 夺旗赛（个人/组队）：人是「步行」状态、没有车，官服这里恒写 0xFFFF；
                    // 写 0 时客户端按 kart id 0 去取模型，取不到 → 结算界面连角色模型都不显示。
                    // 死斗（2026-12-10 实机）：官服同样是 0xFFFF；写 Set_Kart（没装备车时是 0）会让
                    // 结算界面不渲染角色，改 FFFF 后整张结算界面正常显示。
                    ushort resultKartId = (challenger || GameModes.IsCrossover(room.GameType)
                        || GameModes.IsFlagMode(room.GameType) || GameModes.IsDeathMatch(room.GameType))
                        ? (ushort)0xFFFF : p4Config.RiderItem.Set_Kart;
                        if (!challenger && room.IsRpRoom && room.RpKarts.TryGetValue(p4.UserNo, out var rpResult))
                    {
                        resultKartId = rpResult.KartId;
                    }
                    outPacket.WriteUShort(resultKartId);
                    int playerRanking = ranking[p4.ID];
                    // 挑战赛的 TP 列官服恒写 0（9 条记录全 0）。
                    int playerPoint = challenger
                        ? 0
                        : scoreMode
                            ? room.ModeScore(p4.ID)
                            : timeData[p4.ID] == uint.MaxValue ? 0 : RankPoint(room, playerRanking);
                    Log.Debug($"Player {p4.ID} 排名 {playerRanking} 得分 {playerPoint}");
                    outPacket.WriteInt(playerRanking);
                    // 抓包：该 short 在普通组队=2（队伍数），夺旗赛=正赛总夺旗数（3:1 → 4），
                    // 死斗/挑战者/个人=0。写成固定 2 会让夺旗赛按普通组队结算处理。
                    outPacket.WriteShort(ResultTeamField(room));
                    outPacket.WriteByte();

                    var reward = TimeReward.Reward(playerRanking);
                    // 挑战赛按难度在原结算基础上加成：简单无加成 / 普通 +30% / 困难 +50%。
                    // 只放大 RP 与 Lucci，名次和随机性不动。
                    if (challenger)
                    {
                        int bonusPercent = TimeReward.CampaignBonusPercent(room.CampaignDifficulty);
                        if (bonusPercent > 0)
                        {
                            var before = reward;
                            reward = TimeReward.ApplyPercent(before, bonusPercent);
                            Log.Info($"[挑战赛] 难度={room.CampaignDifficulty}(+{bonusPercent}%) {p4.Nickname} 名次={playerRanking} "
                                     + $"RP {before.RP}→{reward.RP} Lucci {before.Lucci}→{reward.Lucci}");
                        }
                    }
                    if (p4Complete)
                    {
                        p4Config.Rider.RP += reward.RP;
                        outPacket.WriteUInt(p4Config.Rider.RP);
                        outPacket.WriteUInt(reward.RP); // Earned RP
                        outPacket.WriteUInt(reward.Lucci); // Earned Lucci
                        p4Config.Rider.Lucci += reward.Lucci;
                        outPacket.WriteUInt(p4Config.Rider.Lucci);
                        ProfileService.Save(p4.UserNo, p4Config);
                    }
                    else
                    {
                        // 档案缺失：奖励相关字段无法获取，仅补 0
                        outPacket.WriteUInt(0); // RP
                        outPacket.WriteUInt(0); // Earned RP
                        outPacket.WriteUInt(0); // Earned Lucci
                        outPacket.WriteUInt(0); // Lucci
                    }
                    outPacket.WriteBytes(new byte[29]);

                    // TP 字段：团队死斗写个人坠落次数，组队夺旗写个人夺旗次数。
                    // 个人夺旗的 team 为 0。
                    if (room.IsTeamMode || scoreMode || challenger)
                    {
                        outPacket.WriteInt(scoreMode ? room.ModeScore(p4.ID) : playerPoint);
                        outPacket.WriteByte(p4.Team); // Team
                    }
                    else
                    {
                        outPacket.WriteInt(0);
                        outPacket.WriteByte(0);
                    }
                    outPacket.WriteBytes(new byte[12]);
                    outPacket.WriteInt(1);
                    outPacket.WriteByte(0);
                    outPacket.WriteUShort(p4Config.RiderItem.Set_Character);
                    outPacket.WriteBytes(new byte[5]);
                    // +92 偏移的语义（2026-11-21 复核官服抓包）：
                    //   组队夺旗 = 该玩家所在队伍的夺旗数（3:1 → 红队 3、蓝队 1，客户端队伍比分读这里）；
                    //   个人夺旗 = **该玩家自己的持旗毫秒**（官服样本 95209 / 55132 / 21485 / 117783）；
                    //   其它模式 = 0。
                    // ⚠ 个人夺旗以前一直写 0（这里只判 IsTeamFlagMode），导致结算界面「占领时间」空白。
                    // GameSlotPacket 里按「秒」累计持旗时长（ms/1000），这里换算回毫秒。
                    int resultFlagField;
                    if (GameModes.IsTeamFlagMode(room.GameType))
                    {
                        resultFlagField = room.TeamModeScore(p4.Team);
                    }
                    else if (GameModes.IsFlagMode(room.GameType))
                    {
                        resultFlagField = room.ModeScore(p4.ID) * 1000;
                    }
                    else
                    {
                        resultFlagField = 0;
                    }
                    outPacket.WriteInt(resultFlagField);
                    outPacket.WriteBytes(new byte[40]);
                    outPacket.WriteHexString("FF");
                    outPacket.WriteBytes(new byte[37]);
                    ClubInfo p4Club = ClubStore.GetByPlayer(p4.UserNo);
                    outPacket.WriteInt(p4Club == null ? 0 : p4Club.Logo);
                    if (room.GameType == GameModes.DeathMatchTeam)
                    {
                        // 死斗.log 的每条 217 字节玩家记录：+188 坠落数，+192 红队得分，+196 蓝队得分。
                        outPacket.WriteBytes(new byte[10]);
                        outPacket.WriteInt(playerPoint);
                        outPacket.WriteInt(room.DeathMatchRedScore);
                        outPacket.WriteInt(room.DeathMatchBlueScore);
                        outPacket.WriteBytes(new byte[17]);
                    }
                    else
                    {
                        outPacket.WriteBytes(new byte[39]);
                    }
                }
            }

            outPacket.WriteInt(aiCount + campaignAi); // AI count
            foreach (RoomMember member in members)
            {
                if (member is Ai a4)
                {
                    outPacket.WriteInt(a4.ID);
                    outPacket.WriteUInt(timeData[a4.ID]);
                    outPacket.WriteByte();

                    // 获取 kart 属性值
                    outPacket.WriteShort(challenger ? (short)0 : a4.Kart);
                    int AiRanking = ranking[a4.ID];
                    int AiPoint = timeData[a4.ID] == uint.MaxValue ? 0 : RankPoint(room, AiRanking);
                    Log.Debug($"AI {a4.ID} 排名 {AiRanking} 得分 {AiPoint}");
                    outPacket.WriteInt(AiRanking);
                    outPacket.WriteShort(0);
                    if (challenger)
                    {
                        outPacket.WriteByte(0);
                        outPacket.WriteInt(0);
                    }
                    else if (room.IsTeamMode || scoreMode)
                    {
                        outPacket.WriteByte(a4.Team); // Team
                        outPacket.WriteInt(scoreMode ? room.ModeScore(a4.ID) : AiPoint);
                    }
                    else
                    {
                        outPacket.WriteByte(0);
                        outPacket.WriteInt(0);
                    }
                }
            }

            // 官服 AI 条目保留真实用时和综合名次，但车、队伍及得分字段仍为 0。
            for (int i = 0; i < campaignAi; i++)
            {
                int aiId = 4 + i;
                outPacket.WriteInt(aiId);
                outPacket.WriteUInt(timeData[aiId]);
                outPacket.WriteByte();
                outPacket.WriteShort(0);              // 车：官服这里也写 0（AI 车由客户端按 aiCampaign 渲染）
                outPacket.WriteInt(ranking[aiId]);
                outPacket.WriteShort(0);
                outPacket.WriteByte(0);               // 队伍：官服写 0
                outPacket.WriteInt(0);                // 得分
            }
            Log.Info($"红队得分 {redTeam} 蓝队得分 {blueTeam}");
            if (challenger)
            {
                outPacket.WriteByte(campaign.TailFlag);
                outPacket.WriteByte(campaign.Final ? (byte)1 : (byte)0);
                outPacket.WriteByte(campaign.TailRound);
                outPacket.WriteBytes(new byte[31]);
            }
            else if (room.GameType == GameModes.DeathMatchTeam)
            {
                // 死斗.log 的 00 01 28：第三字节暂按两队总坠落数解释。
                outPacket.WriteByte(0);
                outPacket.WriteByte(1);
                outPacket.WriteByte((byte)Math.Min(byte.MaxValue, (long)room.DeathMatchRedScore + room.DeathMatchBlueScore));
                outPacket.WriteBytes(new byte[31]);
            }
            else if (teamRace)
            {
                outPacket.WriteByte(perfectWin ? (byte)1 : (byte)0);
                outPacket.WriteBytes(new byte[33]);
            }
            else
            {
                outPacket.WriteBytes(new byte[34]);
            }
            outPacket.WriteHexString("FF FF FF FF 00 00 00 00 00");
            BroadCast(room.RoomId, outPacket);
        }
        // 多人对局统一走这里，且 SettleRoom 已保证每局只结算一次。
        ClubStore.AddRaceActivity(members.OfType<Player>().Select(player => player.Nickname));
        return campaign;
    }

    internal static RoomMember[] DeepCopyMembers(RoomMember[] source)
    {
        var copy = new RoomMember[source.Length];
        for (int i = 0; i < source.Length; i++)
        {
            copy[i] = source[i] switch
            {
                Player p => new Player
                {
                    SlotId = p.SlotId,
                    ID = p.ID,
                    Nickname = p.Nickname,
                    UserNo = p.UserNo,
                    PlayerType = p.PlayerType,
                    Team = p.Team,
                    Session = p.Session,
                    LastPacketReceived = p.LastPacketReceived,
                },
                Ai a => new Ai
                {
                    SlotId = a.SlotId,
                    ID = a.ID,
                    Character = a.Character,
                    Rid = a.Rid,
                    Kart = a.Kart,
                    Balloon = a.Balloon,
                    HeadBand = a.HeadBand,
                    Goggle = a.Goggle,
                    Team = a.Team,
                },
                Close c => new Close
                {
                    SlotId = c.SlotId,
                    ID = c.ID,
                    PlayerType = c.PlayerType,
                },
                _ => null, // null 保持 null
            };
        }
        return copy;
    }
}
