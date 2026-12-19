using System.Collections.Generic;

namespace KartRider;

/// <summary>
/// 组队赛「完胜」判定：胜方全员完赛，并且每一名胜方成员的名次都排在所有对手之前。
/// 只用于组队竞速/组队道具（含 RP、双人组队）的结算尾段首字节，挑战赛/死斗另有固定格式。
/// </summary>
internal static class PerfectWin
{
    public static bool IsPerfectWin(RoomMember[] members,
        IReadOnlyDictionary<int, int> ranking,
        IReadOnlyDictionary<int, uint> timeData,
        byte winnerTeam)
    {
        if (members == null || ranking == null || timeData == null || winnerTeam == 0)
            return false;

        var winnerIds = new List<int>();
        var opponentIds = new List<int>();

        foreach (RoomMember member in members)
        {
            // _IDs 固定 8 格：空槽位是 null，锁定的空槽位是 Close，都不是本局参赛者。
            if (member == null || member is Close)
                continue;
            if (!TryGetMember(member, out int id, out byte team) || team == 0)
                return false;
            if (team == winnerTeam)
                winnerIds.Add(id);
            else
                opponentIds.Add(id);
        }

        // 至少有一支胜方队伍和一名对手；各队人数不要求相等
        if (winnerIds.Count == 0 || opponentIds.Count == 0)
            return false;

        int worstWinnerRank = -1;
        foreach (int id in winnerIds)
        {
            if (!timeData.TryGetValue(id, out uint time) || time == uint.MaxValue)
                return false;
            if (!ranking.TryGetValue(id, out int rank))
                return false;
            if (rank > worstWinnerRank)
                worstWinnerRank = rank;
        }

        foreach (int id in opponentIds)
        {
            if (!ranking.TryGetValue(id, out int opponentRank))
                return false;
            if (worstWinnerRank >= opponentRank)
                return false;
        }

        return true;
    }

    static bool TryGetMember(RoomMember member, out int id, out byte team)
    {
        switch (member)
        {
            case Player player:
                id = player.ID;
                team = player.Team;
                return true;
            case Ai ai:
                id = ai.ID;
                team = ai.Team;
                return true;
            default:
                id = -1;
                team = 0;
                return false;
        }
    }
}
