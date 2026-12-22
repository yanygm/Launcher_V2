using System;
using System.Collections.Generic;
using System.Threading;

namespace KartRider;

/// <summary>
/// 服务端保存的好友邀请入房资格。只在内存中短暂保存，每个被邀请人对同一房间保留最新一条。
/// 资格绑定房间实例，避免房间销毁后同号新房间误用旧邀请。
/// </summary>
internal static class RoomInvitationStore
{
    // 从发出邀请开始计算；不依赖客户端时钟。
    internal const long LifetimeMs = 120_000;

    private static readonly object Gate = new();
    private static readonly Dictionary<(uint InviteeUserNo, int RoomId), Invitation> Pending = new();

    internal sealed class Invitation
    {
        internal uint InviterUserNo { get; }
        internal int RoomId { get; }
        internal object RoomToken { get; }
        internal long ExpiresAt { get; }
        internal bool InUse { get; set; }

        internal Invitation(uint inviterUserNo, int roomId, object roomToken, long expiresAt)
        {
            InviterUserNo = inviterUserNo;
            RoomId = roomId;
            RoomToken = roomToken;
            ExpiresAt = expiresAt;
        }
    }

    /// <summary>
    /// 一次入房尝试对邀请的占用。成功入座后调用 RevokeUser 消费邀请；
    /// 入座失败则 Dispose 释放占用，邀请在到期前仍可重试。
    /// </summary>
    internal sealed class Lease : IDisposable
    {
        private readonly Invitation invitation;
        private int disposed;

        internal uint InviterUserNo => invitation.InviterUserNo;
        internal int RoomId => invitation.RoomId;

        internal Lease(Invitation invitation)
        {
            this.invitation = invitation;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            lock (Gate)
            {
                invitation.InUse = false;
            }
        }
    }

    /// <summary>登记一条新邀请；同一被邀请人对同一房间的旧邀请立即失效。</summary>
    internal static bool Grant(uint inviterUserNo, uint inviteeUserNo, int roomId, object roomToken, long now)
    {
        if (inviterUserNo == 0 || inviteeUserNo == 0 || inviterUserNo == inviteeUserNo
            || roomId <= 0 || roomToken == null)
        {
            return false;
        }

        lock (Gate)
        {
            RemoveExpiredLocked(now);
            Pending[(inviteeUserNo, roomId)] = new Invitation(inviterUserNo, roomId, roomToken, now + LifetimeMs);
            return true;
        }
    }

    /// <summary>
    /// 为一次可能凭邀请免密的入房请求占用邀请。必须同时匹配被邀请人、房间号和房间实例；
    /// 同一邀请同一时刻只能被一次入房尝试占用。
    /// </summary>
    internal static Lease TryAcquire(uint inviteeUserNo, int roomId, object roomToken, long now)
    {
        if (inviteeUserNo == 0 || roomId <= 0 || roomToken == null) return null;

        lock (Gate)
        {
            var key = (inviteeUserNo, roomId);
            if (!Pending.TryGetValue(key, out Invitation invitation)) return null;
            if (now >= invitation.ExpiresAt)
            {
                Pending.Remove(key);
                return null;
            }
            if (invitation.InUse || invitation.RoomId != roomId
                || !ReferenceEquals(invitation.RoomToken, roomToken))
            {
                return null;
            }

            invitation.InUse = true;
            return new Lease(invitation);
        }
    }

    /// <summary>消费或清除该玩家的邀请，例如成功进入任意房间后。</summary>
    internal static void RevokeUser(uint inviteeUserNo)
    {
        if (inviteeUserNo == 0) return;
        lock (Gate)
        {
            List<(uint InviteeUserNo, int RoomId)> keys = null;
            foreach ((uint InviteeUserNo, int RoomId) key in Pending.Keys)
            {
                if (key.InviteeUserNo == inviteeUserNo)
                    (keys ??= new List<(uint InviteeUserNo, int RoomId)>()).Add(key);
            }
            if (keys == null) return;
            foreach ((uint InviteeUserNo, int RoomId) key in keys) Pending.Remove(key);
        }
    }

    /// <summary>房间不再接受邀请入房时撤销该房间实例的全部邀请。</summary>
    internal static void RevokeRoom(int roomId, object roomToken)
    {
        if (roomId <= 0 || roomToken == null) return;

        lock (Gate)
        {
            List<(uint InviteeUserNo, int RoomId)> revoked = null;
            foreach (KeyValuePair<(uint InviteeUserNo, int RoomId), Invitation> pair in Pending)
            {
                if (pair.Value.RoomId == roomId && ReferenceEquals(pair.Value.RoomToken, roomToken))
                    (revoked ??= new List<(uint InviteeUserNo, int RoomId)>()).Add(pair.Key);
            }
            if (revoked == null) return;
            foreach ((uint InviteeUserNo, int RoomId) key in revoked) Pending.Remove(key);
        }
    }

    private static void RemoveExpiredLocked(long now)
    {
        List<(uint InviteeUserNo, int RoomId)> expired = null;
        foreach (KeyValuePair<(uint InviteeUserNo, int RoomId), Invitation> pair in Pending)
        {
            if (now >= pair.Value.ExpiresAt)
                (expired ??= new List<(uint InviteeUserNo, int RoomId)>()).Add(pair.Key);
        }
        if (expired == null) return;
        foreach ((uint InviteeUserNo, int RoomId) key in expired) Pending.Remove(key);
    }
}
