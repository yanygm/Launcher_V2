using ExcData;
using KartRider.Common.Network;
using KartRider.IO.Packet;
using KartRider.Logging;
using Profile;
using RiderData;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace KartRider;

public static class ClientManager
{
    // 线程安全的集合，存储所有客户端会话（键：客户端唯一标识 IP:端口，值：会话对象）
    private static readonly ConcurrentDictionary<string, SessionGroup> _clientSessions = new(StringComparer.Ordinal);

    // 昵称 → 会话索引。原实现每次收包都用 ConcurrentDictionary.Values.FirstOrDefault 线性扫描
    // （Values 会锁住所有桶并复制一份），玩家越多越慢；这里改成 O(1) 查找。
    private static readonly ConcurrentDictionary<string, SessionGroup> _byNickname = new(StringComparer.Ordinal);

    public static ConcurrentDictionary<string, uint> NicknameToUserNO = new(StringComparer.Ordinal);
    public static ConcurrentDictionary<uint, string> UserNOToNickname = new();
    private static readonly object SyncLock = new();

    /// <summary>新连接建立时触发（StartGame 用它替代 netstat 轮询）。</summary>
    public static event Action<SessionGroup> ClientConnected;

    private static TaskCompletionSource<SessionGroup> _pendingConnect;

    /// <summary>
    /// 等待下一个客户端连接（StartGame 用）。超时返回 null。
    /// </summary>
    public static Task<SessionGroup> WaitForClientAsync(TimeSpan timeout)
    {
        var tcs = new TaskCompletionSource<SessionGroup>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _pendingConnect, tcs);

        if (timeout > TimeSpan.Zero)
        {
            var timer = new Timer(_ =>
            {
                if (ReferenceEquals(Volatile.Read(ref _pendingConnect), tcs))
                {
                    tcs.TrySetResult(null);
                }
            }, null, timeout, Timeout.InfiniteTimeSpan);
            tcs.Task.ContinueWith(_ => timer.Dispose(), TaskScheduler.Default);
        }

        return tcs.Task;
    }

    public static void AddClient(SessionGroup session)
    {
        if (session?.Client == null)
        {
            return;
        }

        IPEndPoint clientEndPoint = session.Client.Socket.RemoteEndPoint as IPEndPoint;
        if (clientEndPoint == null) return;

        string clientId = GetClientId(clientEndPoint);
        _clientSessions.TryAdd(clientId, session);

        session.Client.OnDisconnected += s => RemoveClient(s.Socket);

        // 顺序很讲究，踩过一次掉线（2026-11-17 11:19 切频道复现）：
        //
        // 1) 接收侧 IV 必须**先**就绪：发包是异步的，客户端收到首消息后可能立刻回一个加密帧，
        //    此时本地 RIV 若还是 0 就会把加密数据当「明文帧」解析 → 非法明文帧长 → 断开。
        // 2) 首消息本身必须**明文**发出（SIV=0）：客户端就是靠包里的 first_val/second_val
        //    自己算出 IV 的，先加密就成了死循环。
        // 3) 首消息入队后再把 SIV 设成 IV，后续包才加密。
        Keys key = GameSupport.PickFirstMessageKeys(out uint IV);
        session.Client.PendingIv = IV;
        session.Client.RIV = IV;
        GameSupport.SendFirstMessage(session, key);
        session.Client.SIV = IV;
        Log.Info($"客户端 {clientId} 已连接，当前在线数：{_clientSessions.Count}");

        try
        {
            ClientConnected?.Invoke(session);
        }
        catch (Exception ex)
        {
            Log.Warn("[ClientManager] ClientConnected 回调异常", ex);
        }

        Volatile.Read(ref _pendingConnect)?.TrySetResult(session);
    }

    /// <summary>维护 昵称 → 会话 索引。Session.Nickname 变更时调用。</summary>
    public static void BindNickname(SessionGroup group, string oldNickname, string newNickname)
    {
        if (group == null)
        {
            return;
        }
        if (!string.IsNullOrEmpty(oldNickname)
            && _byNickname.TryGetValue(oldNickname, out SessionGroup oldGroup)
            && ReferenceEquals(oldGroup, group))
        {
            _byNickname.TryRemove(oldNickname, out _);
        }
        if (!string.IsNullOrEmpty(newNickname))
        {
            // 改名时 MovePlayerProfile 已把同一个会话迁到新键，保留原登录记录。
            bool existingBinding = _byNickname.TryGetValue(newNickname, out var mapped) && ReferenceEquals(mapped, group);
            _byNickname[newNickname] = group;
            if (existingBinding) return;
            try
            {
                string ip = AdminHistory.SplitIp(group.Client?.GetRemoteAddress());
                AdminHistory.OnLogin(newNickname, ip);
            }
            catch { }
        }
    }

    public static void RemoveClient(Socket clientSocket)
    {
        try
        {
            if (clientSocket == null)
            {
                return;
            }

            SessionGroup client = null;
            string clientId = null;

            try
            {
                IPEndPoint clientEndPoint = clientSocket.RemoteEndPoint as IPEndPoint;
                if (clientEndPoint != null)
                {
                    clientId = GetClientId(clientEndPoint);
                    _clientSessions.TryRemove(clientId, out client);
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"[ClientManager] 取客户端端点失败：{ex.Message}（将按 socket 查找会话）");
            }

            // 端点取不到 / 键对不上时，按 socket 引用再兜一次（否则会话会永久残留）
            if (client == null)
            {
                foreach (var pair in _clientSessions.ToArray())
                {
                    if (pair.Value?.Client?.Socket != null && ReferenceEquals(pair.Value.Client.Socket, clientSocket))
                    {
                        client = pair.Value;
                        clientId = pair.Key;
                        _clientSessions.TryRemove(pair.Key, out _);
                        break;
                    }
                }
                if (client == null)
                {
                    // 正常情况：Disconnect() 会先走 OnDisconnect（清理一次），再触发 OnDisconnected（第二次进来找不到），
                    // 属于预期内的重复调用，用 Debug，避免刷 Warn。
                    Log.Debug($"[ClientManager] socket 对应会话已清理过（clientId={clientId ?? "?"}）");
                    return;
                }
            }

            RemoveSessionCore(client, clientId ?? "?", "socket 断开");
        }
        catch (Exception ex)
        {
            Log.Warn($"[ClientManager] 移除客户端异常：{ex.Message}");
        }
    }

    /// <summary>
    /// 按会话对象清理（心跳/巡检兜底用，幂等）：会话可能已经被移出 _clientSessions，
    /// 但它的房间槽位、昵称索引可能还残留，这里统一收拾。
    /// </summary>
    public static void RemoveClientBySession(SessionGroup client, string reason)
    {
        if (client == null) return;
        string clientId = "?";
        try
        {
            IPEndPoint ep = client.Client?.Socket?.RemoteEndPoint as IPEndPoint;
            if (ep != null) clientId = GetClientId(ep);
        }
        catch { }
        foreach (var pair in _clientSessions.ToArray())
        {
            if (ReferenceEquals(pair.Value, client))
            {
                clientId = pair.Key;
                _clientSessions.TryRemove(pair.Key, out _);
                break;
            }
        }
        RemoveSessionCore(client, clientId, reason);
    }

    /// <summary>会话清理核心：昵称索引、房间槽位（按 Session 引用匹配）、UDP/缓存。</summary>
    private static void RemoveSessionCore(SessionGroup client, string clientId, string reason)
    {
        string nickname = client.Client?.Nickname;

        bool ownsNickname = false;
        if (!string.IsNullOrEmpty(nickname)
            && _byNickname.TryGetValue(nickname, out SessionGroup current)
            && ReferenceEquals(current, client))
        {
            _byNickname.TryRemove(nickname, out _);
            ownsNickname = true;
        }

        // 房间槽位：按 Session 引用匹配，**不再依赖"昵称索引是否指向我"**
        bool removedSlot = false;
        try
        {
            removedSlot = RoomManager.RemovePlayerBySession(client);
        }
        catch (Exception ex)
        {
            Log.Warn($"[ClientManager] 清理 {nickname} 房间槽位异常：{ex.Message}");
        }

        if (ownsNickname)
        {
            try { AdminHistory.OnLogout(nickname); } catch { }
            try { MyRoomData.TryLeaveMyRoom(nickname); } catch { }
            try
            {
                UdpServer.RemoveClient(nickname);
                Bingo.Unload(nickname);
                CleanupSessionCaches(nickname);
            }
            catch (Exception ex)
            {
                Log.Warn($"[ClientManager] 清理玩家 {nickname} 缓存异常：{ex.Message}");
            }
            // 好友下线推送（有 3 秒防抖，切频道不会误报）
            try { NotifyFriendLoginout(nickname, false); } catch { }
        }
        else if (!string.IsNullOrEmpty(nickname) && !removedSlot)
        {
            Log.Debug($"[ClientManager] {nickname} 已由新会话接管，跳过旧会话 {clientId} 的缓存清理");
        }

        if (!string.IsNullOrEmpty(reason) && !string.Equals(reason, "socket 断开", StringComparison.Ordinal))
        {
            Log.Debug($"[ClientManager] {clientId} 断开原因：{reason}");
        }
        Log.Info($"客户端 {clientId} 已断开，当前在线数：{_clientSessions.Count}");
    }

    /// <summary>
    /// 清理"可按需重建"的会话级缓存（路径表、档案、Bingo 进度）。
    ///
    /// 注意：这里**故意不清除** NicknameToUserNO / UserNOToNickname。
    /// 客户端切换频道时会新开连接并用 UserNO 重新握手（PqChannelMovein），
    /// 这两个映射是账号级身份、必须跨连接存活；清掉会导致换频道后服务端
    /// 反查不到昵称、不回包，客户端表现为"整个卡死"。
    /// </summary>
    internal static void CleanupSessionCaches(string nickname)
    {
        if (string.IsNullOrEmpty(nickname))
        {
            return;
        }
        FileName.Forget(nickname);
        ProfileService.Forget(nickname);
    }

    // 下线通知的防抖序号：客户端切频道会先断 TCP 再重连，
    // 如果断线就立刻广播"下线"，好友列表会看到频繁的下线/上线闪烁。
    private static readonly ConcurrentDictionary<uint, long> _friendOfflineSeq = new();
    private static long _nextFriendOfflineSeq;

    // 每个客户端"列表里已经有的 userNO"。客户端收到主动推送是**追加**语义
    // （实测：推 3 次就出现 3 个同名好友，只有客户端自己请求列表时才会整体重建），
    // 所以服务端绝不能反复推完整列表，只补对方还没有的那一条。
    private static readonly ConcurrentDictionary<uint, HashSet<uint>> _friendKnown = new();

    internal static void MarkFriendListDelivered(string nickname, IEnumerable<uint> userNOs)
    {
        if (string.IsNullOrEmpty(nickname))
        {
            return;
        }
        HashSet<uint> set = _friendKnown.GetOrAdd(GetUserNO(nickname), _ => new HashSet<uint>());
        lock (set)
        {
            set.Clear();
            if (userNOs != null)
            {
                foreach (uint u in userNOs)
                {
                    set.Add(u);
                }
            }
        }
    }

/// <summary>
    /// 登录后补发「当前在线名单」：官方好友窗口是在线状态列表，
    /// 而 NotifyFriendLoginout 只在别人登录时推送，导致后登录的人看不到先上线的人。
    /// 这里在 PrLogin 之后把此刻在线的其他人一次性推给新登录者。
    /// </summary>
    public static void PushOnlineRoster(SessionGroup self)
    {
        string me = self?.Client?.Nickname;
        if (string.IsNullOrEmpty(me))
        {
            return;
        }
        var list = new List<KeyValuePair<uint, string>>();
        foreach (SessionGroup group in new List<SessionGroup>(_clientSessions.Values))
        {
            string other = group?.Client?.Nickname;
            if (string.IsNullOrEmpty(other) || string.Equals(other, me, StringComparison.Ordinal))
            {
                continue;
            }
            uint no = GetUserNO(other);
            if (no != 0)
            {
                list.Add(new KeyValuePair<uint, string>(no, other));
            }
        }
        if (list.Count > 0)
        {
            GameSupport.SendMsgrFriendListOf(self, true, list);
            Log.Info($"[Friend] 登录补发在线名单 {me}：{list.Count} 人");
        }
    }

    private static bool IsFriendKnown(string nickname, uint userNO)
    {
        if (!_friendKnown.TryGetValue(GetUserNO(nickname), out HashSet<uint> set))
        {
            return false;
        }
        lock (set)
        {
            return set.Contains(userNO);
        }
    }

    private static void MarkFriendKnown(string nickname, uint userNO)
    {
        HashSet<uint> set = _friendKnown.GetOrAdd(GetUserNO(nickname), _ => new HashSet<uint>());
        lock (set)
        {
            set.Add(userNO);
        }
    }

    /// <summary>
    /// 好友上下线推送（官服 PrNotifyFriendLoginoutPacket，0xA1430B3C）。
    /// 包体 7 字节：[uint32 userNO][uint16 在线状态][uint8 在线状态]。
    ///
    /// 上线：对方列表里没有这个人 → 只推一条的列表（push 是追加语义，推整表会重复）；
    ///       已经有 → 只发 7 字节状态通知。
    /// 下线：只发状态通知，不推列表。延迟 3 秒防抖，避免切频道闪烁。
    /// </summary>
    public static void NotifyFriendLoginout(string nickname, bool online)
    {
        if (string.IsNullOrEmpty(nickname))
        {
            return;
        }
        uint userNo = PlayerIdentity.Find(nickname);
        if (userNo == 0) return;
        if (online)
        {
            _friendOfflineSeq.TryRemove(userNo, out _);
            BroadcastFriendState(userNo, nickname, 1);
            return;
        }

        long seq = Interlocked.Increment(ref _nextFriendOfflineSeq);
        _friendOfflineSeq[userNo] = seq;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(3000).ConfigureAwait(false);
            }
            catch
            {
                return;
            }
            // 3 秒内又上线/又被踢过，序号会变，直接放弃这次下线通知
            if (!_friendOfflineSeq.TryRemove(new KeyValuePair<uint, long>(userNo, seq)))
            {
                return;
            }
            string currentName = PlayerIdentity.FindName(userNo);
            if (currentName == null || GetParent(currentName) != null)
            {
                return; // 已经重新登录（换频道），不发下线
            }
            BroadcastFriendState(userNo, currentName, 0);
        });
    }

    private static void BroadcastFriendState(uint userNO, string nickname, ushort state)
    {
        foreach (SessionGroup group in new List<SessionGroup>(GetClients()))
        {
            string other = group?.Client?.Nickname;
            if (string.IsNullOrEmpty(other) || string.Equals(other, nickname, StringComparison.Ordinal))
            {
                continue;
            }
            try
            {
                if (state == 1 && !IsFriendKnown(other, userNO))
                {
                    // 新好友：只推这一条（追加语义，推整表会导致名单重复）
                    GameSupport.SendMsgrFriendListOf(group, repeat: true,
                        new List<KeyValuePair<uint, string>> { new KeyValuePair<uint, string>(userNO, nickname) });
                    MarkFriendKnown(other, userNO);
                    continue;
                }
                using (OutPacket outPacket = new OutPacket("PrNotifyFriendLoginoutPacket"))
                {
                    outPacket.WriteUInt(userNO);
                    outPacket.WriteUShort(state);
                    outPacket.WriteByte((byte)state);
                    group.Client.Send(outPacket);
                }
            }
            catch (Exception ex)
            {
                Log.Debug($"[Friend] 上下线通知发送失败 {other}: {ex.Message}");
            }
        }
    }

    public static List<string> GetOnlinePlayers()
    {
        List<string> OnlinePlayers = new List<string>();
        foreach (var session in _clientSessions.Values)
        {
            if (!string.IsNullOrEmpty(session.Client.Nickname))
            {
                OnlinePlayers.Add(session.Client.Nickname);
            }
        }
        return OnlinePlayers;
    }

    public static ICollection<SessionGroup> GetClients() => _clientSessions.Values;

    public static int OnlineCount => _clientSessions.Count;

    public static SessionGroup GetParent(string nickname)
    {
        if (string.IsNullOrEmpty(nickname))
        {
            return null;
        }
        return _byNickname.TryGetValue(nickname, out SessionGroup group) ? group : null;
    }

    // 生成客户端唯一标识（IP:端口）
    public static string GetClientId(IPEndPoint endPoint)
    {
        return $"{endPoint.Address}:{endPoint.Port}";
    }

    public static IPEndPoint ClientToIPEndPoint(string input)
    {
        if (string.IsNullOrEmpty(input))
            return null;

        int colonIndex = input.LastIndexOf(':');
        if (colonIndex == -1)
            return null;

        string ipPart = input.Substring(0, colonIndex);
        string portPart = input.Substring(colonIndex + 1);

        if (!IPAddress.TryParse(ipPart, out IPAddress ipAddress))
            return null;

        if (!int.TryParse(portPart, out int port) || port < 0 || port > 65535)
            return null;

        return new IPEndPoint(ipAddress, port);
    }

    // 查询是否存在指定昵称的客户端（用索引，避免全表扫描 + 1ms Poll）
    public static bool HasClientWithNickname(string nickname)
    {
        if (string.IsNullOrEmpty(nickname))
        {
            return false;
        }
        if (!_byNickname.TryGetValue(nickname, out SessionGroup group) || group?.Client?.Socket == null)
        {
            return false;
        }

        try
        {
            Socket socket = group.Client.Socket;
            // Poll(0) 只做一次非阻塞探测，不再阻塞 1ms
            bool readable = socket.Poll(0, SelectMode.SelectRead);
            bool hasData = socket.Available > 0;
            return readable && !hasData ? false : socket.Connected;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>判断旧会话是否"真的在线"（半开连接不算）：TCP 或 UDP 90 秒内有活动即认为在线。</summary>
    public static bool IsSessionLikelyAlive(SessionGroup group)
    {
        if (group?.Client == null) return false;
        if (group.Client.mDisconnected != 0) return false;
        long now = Environment.TickCount64;
        long tcpIdle = now - group.Client.LastReceiveTime;
        if (tcpIdle < 90000) return true;
        if (!string.IsNullOrEmpty(group.Client.Nickname))
        {
            long udpIdle = UdpServer.GetUdpIdle(group.Client.Nickname, now);
            if (udpIdle < 90000) return true;
        }
        return false;
    }

    /// <summary>登录冲突被拒绝时，把昵称索引恢复给旧会话（避免旧会话"活着但查不到"）。</summary>
    public static void RestoreNicknameIndex(string nickname, SessionGroup oldGroup, SessionGroup currentGroup)
    {
        if (string.IsNullOrEmpty(nickname) || oldGroup?.Client == null) return;
        if (_byNickname.TryGetValue(nickname, out SessionGroup g) && ReferenceEquals(g, currentGroup))
        {
            _byNickname[nickname] = oldGroup;
        }
    }

    public static uint GetUserNO(string Nickname)
    {
        if (string.IsNullOrEmpty(Nickname))
        {
            return 0;
        }

        lock (SyncLock)
        {
            if (NicknameToUserNO.TryGetValue(Nickname, out uint existingUserNO))
            {
                return existingUserNO;
            }

            uint newUserNO = PlayerIdentity.GetOrCreate(Nickname);
            NicknameToUserNO[Nickname] = newUserNO;
            UserNOToNickname[newUserNO] = Nickname;
            return newUserNO;
        }
    }

    public static string GetNickname(uint UserNO)
    {
        if (UserNOToNickname.TryGetValue(UserNO, out string nickname))
        {
            return nickname;
        }
        return null;
    }

    internal static void MovePlayerProfile(string oldName, string newName, string oldPath, string newPath)
    {
        lock (SyncLock)
        {
            PlayerIdentity.MoveProfile(oldName, newName, oldPath, newPath);
            FileName.Forget(oldName);
            FileName.Forget(newName);
            UpdateNickname(oldName, newName);
        }
    }

    public static void UpdateNickname(string oldNickname, string newNickname)
    {
        if (string.IsNullOrEmpty(oldNickname) || string.IsNullOrEmpty(newNickname))
        {
            return;
        }

        lock (SyncLock)
        {
            uint userNO = PlayerIdentity.Find(newNickname);
            if (userNO == 0) return;
            NicknameToUserNO.TryRemove(oldNickname, out _);
            NicknameToUserNO[newNickname] = userNO;
            UserNOToNickname[userNO] = newNickname;
        }

        _byNickname.TryRemove(oldNickname, out SessionGroup group);
        if (group != null)
        {
            _byNickname[newNickname] = group;
        }
        ProfileService.OnNicknameChanged(oldNickname, newNickname);
    }
}
