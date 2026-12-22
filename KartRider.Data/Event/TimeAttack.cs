using KartRider;
using KartRider.Common.Utilities;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

public static class TimeAttack
{
    public static XDocument timeAttackMission = new XDocument();
    public static XDocument timeAttackCompetitive = new XDocument();
    public static XDocument timeAttackCompetitiveData = new XDocument();

    internal sealed record DuelPeriod(uint Track, DateTime Start, DateTime End, XElement[] Missions)
    {
        internal string Key => FormattableString.Invariant($"{Track:X8}:{Start:yyyyMMddHHmmss}:{End:yyyyMMddHHmmss}");
    }

    internal sealed record DuelAttempt(DuelPeriod Period, byte Level);

    internal static List<DuelPeriod> GetDuelPeriods(DateTime now)
    {
        var periods = new Dictionary<uint, DuelPeriod>();
        // period 的结束时间精确到秒，05:59:59 整秒仍然有效。
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));
        foreach (XElement duel in timeAttackMission.Descendants("duelMission"))
        {
            string trackId = (string)duel.Attribute("trackId");
            if (string.IsNullOrWhiteSpace(trackId)) continue;
            uint track = Adler32Helper.GenerateAdler32_UNICODE(trackId, 0);
            foreach (XElement set in duel.Elements("missionSet"))
            {
                string[] dates = ((string)set.Attribute("period"))?.Split('~', StringSplitOptions.TrimEntries);
                if (dates?.Length != 2
                    || !DateTime.TryParseExact(dates[0], "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime start)
                    || !DateTime.TryParseExact(dates[1], "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime end)
                    || now < start || now > end)
                    continue;

                XElement[] missions = set.Elements("mission").ToArray();
                if (missions.Length > 0 && (!periods.TryGetValue(track, out var current) || start > current.Start))
                    periods[track] = new DuelPeriod(track, start, end, missions);
            }
        }
        return periods.Values.ToList();
    }

    public static List<string> GetCompetitive()
    {
        var extractor = new TrackIdExtractor();
        return extractor.GetCurrentWeekTrackIds(timeAttackCompetitive);
    }

    public static Dictionary<uint, TrackData> GetTrackDictionary()
    {
        CompleteTrackScoreCalculator calculator = new CompleteTrackScoreCalculator();
        return calculator.LoadFromXml(timeAttackCompetitiveData);
    }
}
