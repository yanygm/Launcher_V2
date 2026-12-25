using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using KartRider.IO.Packet;
using KartRider.Logging;
using KartRider_PacketName;
using Profile;

namespace KartRider;

public static class GameSessionGate
{
    private sealed record Passport(string LoginTicket, ushort? ClientVersion);
    private sealed record Transfer(IPAddress Address, ChannelWire Target, long Deadline);
    private static readonly object[] Locks = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();
    private static readonly Dictionary<uint, Transfer> Pending = new();
    private static readonly ConditionalWeakTable<SessionGroup, object> Verified = new();
    private static volatile Func<string, uint> consume;
    internal static volatile bool Required;

    public static void Install(Func<string, uint> verify)
    {
        ArgumentNullException.ThrowIfNull(verify);
        Required = true;
        consume = verify;
    }

    public static void Uninstall()
    {
        consume = null; // 不降级到旧昵称登录
        Verified.Clear();
        lock (Pending) Pending.Clear();
    }

    private static bool Current(SessionGroup s) => s.UserNo != 0 && !string.IsNullOrEmpty(s.Client.Nickname)
        && ReferenceEquals(ClientManager.GetParent(s.Client.Nickname), s);

    // 在会话锁内、原始包日志之前调用。返回 true 表示已处理或拒绝。
    internal static bool Handle(SessionGroup s, PacketName name, InPacket p)
    {
        if (!Required) return false;
        try
        {
            bool verified = Verified.TryGetValue(s, out _);
            if (consume != null)
            {
                switch (name)
                {
                    case PacketName.PqCnAuthenLogin:
                        if (!verified && Login(s, p)) return true;
                        break;
                    case PacketName.PqChannelMovein:
                        if (MoveIn(s, p, verified)) return true;
                        break;
                    case PacketName.PqLogin:
                        if (verified && Current(s) && Dispatch(s, name, p)) return true;
                        break;
                    default:
                        if (verified && Current(s)) return false;
                        break;
                }
            }
        }
        catch (Exception ex) { Log.Warn($"[GameSession] {name} 处理异常: {ex.GetType().Name}"); }
        Log.Warn($"[GameSession] 拒绝 {name}");
        s.Client.Disconnect();
        return true;
    }

    private static bool Login(SessionGroup s, InPacket p)
    {
        int first = p.ReadInt(), second = p.ReadInt();
        var passport = JsonSerializer.Deserialize<Passport>(Base64Helper.Decode(p.ReadString(true)));
        ushort expected = ProfileService.SettingConfig.ClientVersion;
        if (passport?.ClientVersion is not ushort version || (expected != 0 && expected != version)) return false;
        uint id = consume?.Invoke(passport.LoginTicket) ?? 0;
        if (id == 0) return false;
        lock (Locks[id % Locks.Length])
        {
            string nickname = ClientManager.GetNickname(id);
            if (string.IsNullOrEmpty(nickname) || ClientManager.FindCurrentUserNo(nickname) != id
                || ClientManager.IsSessionLikelyAlive(ClientManager.GetParent(nickname))) return false;
            using var trusted = new OutPacket("PqCnAuthenLogin");
            trusted.WriteInt(first);
            trusted.WriteInt(second);
            trusted.WriteString(Base64Helper.Encode(JsonHelper.Serialize(new DataPacket { Nickname = nickname, ClientVersion = version })), true);
            using var packet = new InPacket(trusted.ToArray()) { Position = sizeof(uint) };
            if (!Dispatch(s, PacketName.PqCnAuthenLogin, packet) || s.UserNo != id || !Current(s)) return false;
            lock (Pending) Pending.Remove(id);
            Verified.GetValue(s, _ => new object());
            return true;
        }
    }

    internal static void RecordSwitch(SessionGroup s, ChannelWire target)
    {
        if (!Required || !Verified.TryGetValue(s, out _) || s.Client.Socket.RemoteEndPoint is not IPEndPoint remote) return;
        lock (Locks[s.UserNo % Locks.Length])
        lock (Pending)
        {
            if (!Current(s)) return;
            long now = Environment.TickCount64;
            foreach (var expired in Pending.Where(x => x.Value.Deadline <= now).ToArray()) Pending.Remove(expired.Key);
            Pending[s.UserNo] = new(remote.Address, target, now + 10000);
        }
    }

    private static bool MoveIn(SessionGroup s, InPacket p, bool verified)
    {
        int pos = p.Position;
        uint id = p.ReadUInt();
        var target = ChannelWire.FromMoveIn(p.ReadUInt());
        lock (Locks[id % Locks.Length])
        {
            if (verified)
            {
                if (s.UserNo != id || !Current(s)) return false;
            }
            else
            {
                if (s.Client.Socket.RemoteEndPoint is not IPEndPoint remote) return false;
                lock (Pending)
                {
                    if (!Pending.TryGetValue(id, out var transfer) || transfer.Deadline <= Environment.TickCount64
                        || !transfer.Address.Equals(remote.Address)) return false;
                    if (!transfer.Target.Matches(target))
                    {
                        Log.Warn($"[ChannelMoveIn] 频道不匹配 expected={transfer.Target.Channel} actual={target.Channel} extraMatch={transfer.Target.Extra == target.Extra}");
                        return false;
                    }
                    Pending.Remove(id);
                }
            }
            p.Position = pos;
            if (!Dispatch(s, PacketName.PqChannelMovein, p) || s.UserNo != id || !Current(s)) return false;
            Verified.GetValue(s, _ => new object());
            return true;
        }
    }

    private static bool Dispatch(SessionGroup s, PacketName name, InPacket p) =>
        PacketDispatcher.Dispatch(typeof(ClientSession), name, p, p.ToArray(), s, null, throwOnHandlerError: true, builtInOnly: true);
}
