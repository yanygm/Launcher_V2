using System;
using System.Collections.Generic;
using System.Linq;

namespace KartRider;

internal sealed class CampaignRoundResult
{
    public Dictionary<int, uint> Times { get; private init; }
    public Dictionary<int, int> Ranking { get; private init; }
    public bool Won { get; private init; }
    public bool Final { get; private init; }
    public byte WinnerTeam => Won ? (byte)2 : (byte)1;
    public byte TailFlag { get; private init; }
    public byte TailRound { get; private init; }

    public static CampaignRoundResult Build(IEnumerable<int> playerIds, IEnumerable<int> aiIds,
        IReadOnlyDictionary<int, uint> reportedTimes, int round, int startedPlayerCount)
    {
        var players = playerIds.ToHashSet();
        var times = players.Union(aiIds).ToDictionary(id => id,
            id => reportedTimes.TryGetValue(id, out uint time) && time != 0 ? time : uint.MaxValue);
        var ordered = times.OrderBy(entry => entry.Value).ThenBy(entry => entry.Key).ToArray();
        var ranking = new Dictionary<int, int>(ordered.Length);
        for (int i = 0; i < ordered.Length; i++)
        {
            ranking.Add(ordered[i].Key, i);
        }

        bool won = ordered.Length > 0 && ordered[0].Value != uint.MaxValue && players.Contains(ordered[0].Key);
        // 09:52 官服：两人第 1 局胜 01 00 01，第 2 局败 00 01 00。
        // 09:46 官服：四人胜局的首字节为 0（此字段语义未知，只按样本保留该差异）。
        return new CampaignRoundResult
        {
            Times = times,
            Ranking = ranking,
            Won = won,
            Final = !won || round >= GameModes.CampaignMaxRounds,
            TailFlag = (byte)(won && startedPlayerCount < 4 ? 1 : 0),
            TailRound = won ? (byte)Math.Clamp(round, 1, GameModes.CampaignMaxRounds) : (byte)0,
        };
    }
}
