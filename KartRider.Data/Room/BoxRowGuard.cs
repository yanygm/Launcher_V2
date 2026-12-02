using System.Collections.Generic;
using KartRider.Logging;

namespace KartRider;

/// <summary>
/// 防连吃：同一排道具箱最多吃 <see cref="MaxPerRow"/> 个，换排自动清零。
///
/// “排”用拾取坐标判定：与当前排中心的距离 ≤ <see cref="RowRadius"/> 视为同一排。
/// 实测（矿山 斜坡捷径 / 龙行华夏 龙之遗迹）：排内最大 13~17，排间最小 41~55，25 处在中间。
/// 不使用时间窗：只要没有换排，第 3 个起一律不发。
/// </summary>
internal sealed class BoxRowGuard
{
    /// <summary>同排判定半径（游戏坐标单位）。</summary>
    internal const float RowRadius = 25f;

    /// <summary>同一排最多拾取次数。</summary>
    internal const int MaxPerRow = 2;

    private sealed class State
    {
        public float X;
        public float Y;
        public float Z;
        public int Count;
        public readonly List<int> Boxes = new();
    }

    private readonly object sync = new();
    private readonly Dictionary<int, State> states = new();
    private uint race;

    /// <summary>新一局时清空所有玩家的排状态。</summary>
    internal void Reset()
    {
        lock (sync)
        {
            states.Clear();
            race = 0;
        }
    }

    /// <summary>
    /// 判定这次拾取是否放行。
    /// </summary>
    /// <param name="raceKey">局标识（用房间 StartTicks），变化即视为新一局</param>
    /// <param name="playerId">拾取者槽位</param>
    /// <param name="boxId">箱子编号（segment 第 2~3 字节，小端）</param>
    internal bool Allow(uint raceKey, int playerId, int boxId, float x, float y, float z)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
        {
            return true;
        }

        lock (sync)
        {
            if (race != raceKey)
            {
                race = raceKey;
                states.Clear();
            }

            if (!states.TryGetValue(playerId, out State state))
            {
                state = new State { X = x, Y = y, Z = z, Count = 1 };
                state.Boxes.Add(boxId);
                states[playerId] = state;
                return true;
            }

            float dx = x - state.X;
            float dy = y - state.Y;
            float dz = z - state.Z;
            bool sameRow = dx * dx + dy * dy + dz * dz <= RowRadius * RowRadius;

            if (!sameRow)
            {
                state.X = x;
                state.Y = y;
                state.Z = z;
                state.Count = 1;
                state.Boxes.Clear();
                state.Boxes.Add(boxId);
                return true;
            }

            if (state.Count >= MaxPerRow)
            {
                Log.Info($"[BoxRow] 玩家槽位 {playerId} 连吃被拦：本排已吃 [{string.Join(",", state.Boxes)}]，本次箱 {boxId} @({x:F1},{y:F1},{z:F1})");
                return false;
            }

            state.Count++;
            state.Boxes.Add(boxId);
            // 排中心做增量均值，沿排移动时仍然稳定
            state.X += (x - state.X) / state.Count;
            state.Y += (y - state.Y) / state.Count;
            state.Z += (z - state.Z) / state.Count;
            return true;
        }
    }
}
