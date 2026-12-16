using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using KartRider.Logging;
using Profile;
using RiderData;

namespace KartRider;

internal sealed class FavoriteRoomTracks
{
    internal const string ManualTrackLocked = "星标随机已锁定选图。关闭方式：#星标随机 关闭。";

    private readonly uint _owner;
    private readonly uint _originalTrack;
    private readonly uint _originalFixedTrack;
    private readonly RandomTrack.TrackCycle _cycle = new();
    private List<uint> _favorites;
    private bool _played;

    private FavoriteRoomTracks(GameRoom room, uint owner, List<uint> favorites)
    {
        _owner = owner;
        _originalTrack = room.track;
        _originalFixedTrack = room.AiFixedTrack ? room.trackTemp : 0;
        _favorites = favorites;
    }

    internal static string Change(GameRoom room, Player player, string action, out bool updateSlots)
    {
        lock (room.Sync)
        {
            updateSlots = false;
            var current = room.FavoriteTracks;
            bool isHost = player.ID == room.RoomMaster;
            bool busy = room.Started || Volatile.Read(ref room.StartGate) != 0 || room.CampaignPending;
            switch (action)
            {
                case "":
                case "开启":
                case "開啟":
                    if (!isHost) return "只有房主可以开启星标随机。";
                    if (current != null) return "星标随机已开启。可用 #星标随机 刷新 或 #星标随机 关闭。";
                    if (busy) return "请回到房间后再开启星标随机。";
                    break;
                case "刷新":
                case "关闭":
                case "關閉":
                    if (current == null) return "星标随机尚未开启。";
                    if (!isHost && current._owner != PlayerIdentity.Find(player.Nickname))
                        return "只有房主或开启者可以刷新、关闭星标随机。";
                    if (action == "刷新") break;
                    if (busy) return "请回到房间后再关闭星标随机。";
                    room.track = current._originalTrack;
                    room.trackTemp = current._originalFixedTrack;
                    room.AiFixedTrack = current._originalFixedTrack != 0;
                    room.FavoriteTracks = null;
                    updateSlots = true;
                    return "已关闭星标随机，恢复原选图，可以手动换图。";
                default:
                    return "用法：#星标随机 [开启 / 刷新 / 关闭]";
            }

            List<uint> favorites;
            uint ownerId;
            string owner = current == null ? player.Nickname : PlayerIdentity.FindName(current._owner);
            if (owner == null) return "找不到开启星标随机的玩家档案，房间选图保持不变。";
            try
            {
                favorites = FavoriteItem.LoadTrackList(owner).GetAllTracks();
                ownerId = current?._owner ?? ClientManager.GetUserNO(owner);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Warn($"[FavoriteTracks] 无法读取 {owner} 的星标赛道：{ex.Message}");
                return "读取星标赛道失败，房间选图保持不变。";
            }

            if (favorites.Count == 0)
                return current == null ? "你的星标赛道为空，未开启星标随机。" : "星标赛道为空，保留刷新前的列表。";

            var pool = BuildPool(room, favorites);
            if (pool.Count == 0)
                return current == null ? "星标列表中没有适合当前模式的赛道，未开启星标随机。" : "星标列表中没有适合当前模式的赛道，保留刷新前的列表。";

            if (current == null)
            {
                current = new FavoriteRoomTracks(room, ownerId, favorites);
                room.FavoriteTracks = current;
                room.AiFixedTrack = false;
                room.track = current._cycle.Pick(pool);
                updateSlots = true;
                return $"已开启星标随机（{pool.Count} 张）：{RandomTrack.GetTrackName(room.track)}。手动选图已锁定。";
            }

            current._favorites = favorites;
            if (busy) return $"已刷新星标列表（{pool.Count} 张），下次选图时生效。";

            current.Select(room, pool, out updateSlots);
            return $"已刷新星标列表（{pool.Count} 张）：{RandomTrack.GetTrackName(room.track)}。";
        }
    }

    // 调用方持有 room.Sync；预选不计入已跑，开跑时才记入这一轮。
    internal bool Prepare(GameRoom room, out bool changed) => Select(room, BuildPool(room, _favorites), out changed);

    internal void MarkPlayed(uint track)
    {
        _cycle.MarkPlayed(track);
        _played = true;
    }

    private bool Select(GameRoom room, List<uint> pool, out bool changed)
    {
        changed = false;
        if (pool.Count == 0) return false;
        if (_played || !pool.Contains(room.track))
        {
            uint next = _cycle.Pick(pool);
            changed = room.track != next;
            room.track = next;
            _played = false;
        }
        return true;
    }

    private static List<uint> BuildPool(GameRoom room, List<uint> favorites)
    {
        string required = GameModes.TrackGameType(room.GameType);
        bool speedRoom = room.RandomTrackGameType == 0;
        bool rpSpeed = GameModes.IsRpSpeedMode(room.GameType);
        bool rp = GameModes.IsRpMode(room.GameType);
        bool campaign = GameModes.IsChallenger(room.GameType);
        bool ai = room.GetAiCount() > 0;

        return favorites.Distinct().Where(hash =>
            RandomTrack.TrackList.TryGetValue(hash, out var track)
            && !track.blocked && !track.missing && !track.nameFallback
            && !string.IsNullOrEmpty(track.ID) && !string.IsNullOrEmpty(track.Name)
            && (required != null
                ? string.Equals(track.gameType, required, StringComparison.OrdinalIgnoreCase)
                : track.gameType == "item" || speedRoom && track.gameType == "speed")
            && (!speedRoom || !track.onlyItem)
            && (!rpSpeed || track.gameType == "speed")
            && (!rp || !RandomTrack.IsCrazyTrack(track))
            && (!campaign || !RandomTrack.IsReverseTrack(hash))
            && (!(ai || campaign) || track.basicAi))
            .ToList();
    }
}
