using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using KartRider.IO.Packet;

namespace KartRider;

// 仅负责新连接的频道交接。已绑定的当前连接不需要再次交接身份。
internal static class ChannelTransfers
{
    private sealed record Transfer(IPAddress Address, ChannelWire Target, long Deadline);
    private static readonly Dictionary<uint, Transfer> Pending = new();

    internal static void Cancel(uint userNo)
    {
        lock (Pending) Pending.Remove(userNo);
    }

    internal static void RecordSwitch(SessionGroup session, ChannelWire target)
    {
        if (session.UserNo == 0 || session.Client.Socket.RemoteEndPoint is not IPEndPoint remote) return;
        lock (Pending)
        {
            if (!ReferenceEquals(ClientManager.GetParent(session.UserNo), session)) return;
            long now = Environment.TickCount64;
            foreach (var expired in Pending.Where(x => x.Value.Deadline <= now).Select(x => x.Key).ToArray())
                Pending.Remove(expired);
            Pending[session.UserNo] = new(remote.Address, target, now + 10000);
        }
    }

    internal static bool AuthorizeMoveIn(SessionGroup session, uint userNo, ChannelWire target)
    {
        if (userNo == 0) return false;
        if (session.UserNo != 0)
            return session.UserNo == userNo && ReferenceEquals(ClientManager.GetParent(userNo), session);
        if (session.Client.Socket.RemoteEndPoint is not IPEndPoint remote) return false;
        lock (Pending)
        {
            if (!Pending.TryGetValue(userNo, out var transfer) || transfer.Deadline <= Environment.TickCount64
                || !transfer.Address.Equals(remote.Address) || !transfer.Target.Matches(target)) return false;
            return Pending.Remove(userNo);
        }
    }
}
