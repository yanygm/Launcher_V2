namespace KartRider;

/// <summary>
/// 多人模式判定与规则。
///
/// 模式号来自客户端 channel.xml / ChCreateRoomRequestPacket（抓包核对）：
///   7  - 夺旗赛（团队）
///   8  - 夺旗赛（个人）
///   17 - 挑战者模式（4 人同队）
///   57 - 死斗（个人）
///   58 - 死斗（团队）
///
/// 夺旗赛和团队死斗按模式积分结算，没有冲线名次：
///   - 夺旗赛：GameFlagRequestAddScorePacket(byte team) → GameFlagSetScorePacket(uint red, uint blue)
///   - 团队死斗：GameDeathMatchRequestAddScorePacket(byte 坠落方阵营)
///              → GameDeathMatchSetScorePacket(int 红队得分, int 蓝队得分, int 坠落玩家ID)
///   - 组队加速槽：GameTeamBoosterRequestAddGaugePacket(byte team, float value) → GameTeamBoosterSetGaugePacket(byte team, float gauge)
///
/// 抓包实测的正赛时长：夺旗赛 180000ms、死斗 150000ms（结算包里的 time 字段）。
/// </summary>
public static class GameModes
{
    public const byte FlagTeam = 7;
    public const byte FlagIndividual = 8;
    public const byte Challenger = 17;
    public const byte DeathMatchIndividual = 57;
    public const byte DeathMatchTeam = 58;

    /// <summary>组队竞速 无限 RP 赛（channel.xml: bokbulbokSpeedTeamInfinit, createSpeed=4）。</summary>
    public const byte RpSpeedTeam = 30;

    /// <summary>组队道具 RP 赛（channel.xml: bokbulbokItemNewItemTeam, createSpeed=7）。暂未启用。</summary>
    public const byte RpItemTeam = 28;

    /// <summary>个人竞速 无限 RP 赛（channel.xml: bokbulbokSpeedIndi / bokbulbokSpeedIndiInfinit, gameType=29）。</summary>
    public const byte RpSpeedIndi = 29;

    /// <summary>个人道具 RP 赛（channel.xml: bokbulbokItemNewItemIndi, gameType=27）。暂未启用。</summary>
    public const byte RpItemIndi = 27;

    /// <summary>
    /// 个人混战（channel.xml: crossoverIndi, gameType=70）。竞速物理 + 道具箱的个人赛。
    /// 官服抓包（`官服个人混战模式抓包.pcapng`）：建房 raw=70、会话包 `46 07`、
    /// 列表条目 mode=70 且基础模式字节为 0、结算 8 人 1792B（胜方 0 / team 全 0 /
    /// kart 全 0xFFFF / 未完赛 0xFFFFFFFF）、抽到的图是 item 类（fengshen_I01）。
    /// </summary>
    public const byte CrossoverIndi = 70;

    /// <summary>是否为个人混战模式。</summary>
    public static bool IsCrossover(byte gameType) => gameType == CrossoverIndi;

    /// <summary>夺旗赛正赛时长（抓包：结算 time = 180000）。</summary>
    public const int FlagRaceDurationMs = 180_000;

    /// <summary>死斗正赛时长（抓包：结算 time = 150000）。</summary>
    public const int DeathMatchDurationMs = 150_000;

    /// <summary>挑战者模式房间人数上限（抓包：4 人全部坐在蓝队 0~3 号格）。</summary>
    public const int ChallengerMaxPlayers = 4;

    public static bool IsFlagMode(byte gameType) =>
        gameType == FlagTeam || gameType == FlagIndividual;

    /// <summary>团队夺旗（红蓝两队各自累计夺旗数）。</summary>
    public static bool IsTeamFlagMode(byte gameType) => gameType == FlagTeam;

    public static bool IsDeathMatch(byte gameType) =>
        gameType == DeathMatchIndividual || gameType == DeathMatchTeam;

    public static bool IsChallenger(byte gameType) => gameType == Challenger;

    /// <summary>RP 赛（福不福）：开赛前由服务端随机分配车辆。</summary>
    public static bool IsRpMode(byte gameType) =>
        gameType == RpSpeedTeam || gameType == RpItemTeam || gameType == RpSpeedIndi || gameType == RpItemIndi;

    /// <summary>组队竞速类（3 = 普通，30 = 无限 RP）。名次/阵营判定都按这一套。</summary>
    public static bool IsTeamSpeed(byte gameType) => gameType == 3 || gameType == RpSpeedTeam;

    /// <summary>组队道具类（4 = 普通，28 = RP）。</summary>
    public static bool IsTeamItem(byte gameType) => gameType == 4 || gameType == RpItemTeam;

    /// <summary>个人竞速类（1 = 普通，29 = 无限 RP）。</summary>
    public static bool IsIndiSpeed(byte gameType) => gameType == 1 || gameType == RpSpeedIndi;

    /// <summary>个人道具类（2 = 普通，27 = RP）。</summary>
    public static bool IsIndiItem(byte gameType) => gameType == 2 || gameType == RpItemIndi;

    /// <summary>RP 竞速（无限）。</summary>
    public static bool IsRpSpeedMode(byte gameType) => gameType == RpSpeedTeam || gameType == RpSpeedIndi;

    /// <summary>RP 道具（暂未启用，先按普通组队道具处理）。</summary>
    public static bool IsRpItemMode(byte gameType) => gameType == RpItemTeam || gameType == RpItemIndi;

    /// <summary>按红/蓝两队分席位（4+4 格）的模式。</summary>
    public static bool IsTeamGameType(byte gameType) =>
        gameType == 3 || gameType == 4 || gameType == FlagTeam ||
        gameType == DeathMatchTeam || gameType == RpSpeedTeam || gameType == RpItemTeam;

    /// <summary>按阵营积分结算的模式（没有冲线名次）。</summary>
    public static bool IsScoreMode(byte gameType) =>
        IsFlagMode(gameType) || gameType == DeathMatchTeam;

    /// <summary>合理的冲线用时（5 秒至 4 小时），排除未完赛标记与无效成绩。</summary>
    internal static bool IsValidFinishTime(uint time) => time >= 5000 && time <= 4u * 60 * 60 * 1000;

    /// <summary>会使用道具箱的模式（决定 AI 车辆池 / 随机赛道池）。</summary>
    public static bool IsItemEnabled(byte gameType) =>
        gameType == 2 || gameType == 4 || IsFlagMode(gameType) || IsDeathMatch(gameType)
        || gameType == RpItemTeam || gameType == RpItemIndi
        || gameType == CrossoverIndi;   // 个人混战：有道具箱

    /// <summary>正赛时长；0 表示按冲线结算。</summary>
    public static int RaceDurationMs(byte gameType)
    {
        if (IsFlagMode(gameType))
        {
            return FlagRaceDurationMs;
        }
        if (IsDeathMatch(gameType))
        {
            return DeathMatchDurationMs;
        }
        return 0;
    }

    /// <summary>开启挑战者/AI 指令模式的房间：开局下发 GrCommandStartAiPacket。</summary>
    public static bool UsesAiStartPacket(byte gameType) => IsChallenger(gameType);

    /// <summary>挑战赛一局三盘（官服抓包：三局地图不同、第三局打完才回房间）。</summary>
    public const int CampaignMaxRounds = 3;

    /// <summary>
    /// 挑战赛三局制总开关。2026-11-17 00:49 重新打开（之前因为结算闪退关过）：
    /// 改成照抄官服 —— state=3 / state=4 都用**每人 84 字节的回声负载**（抓包实证两者只差 state 与 tick），
    /// 结算顺序也按官服（NextStage → Result → state=4）。若仍闪退，把这里改回 false 即可回退到单局。
    /// </summary>
    public const bool CampaignSeriesEnabled = true;

    /// <summary>房间人数上限修正：挑战者模式固定 4 人。</summary>
    public static int ClampMaxPlayers(byte gameType, int maxPlayers)
    {
        if (IsChallenger(gameType))
        {
            return ChallengerMaxPlayers;
        }
        return maxPlayers;
    }

    /// <summary>
    /// 入座时的默认队伍：挑战者模式全员 2 队（0~3 号格）；团队模式按人数平衡。
    /// 官服抓包（挑战赛，模式 17）逐字节核对：槽位包末尾 8 个 int 是每格成员 ID，
    /// 4 人房里是 0,1,2,3,-1,-1,-1,-1 —— 真人在 0~3 号格；
    /// 每个玩家块里的队伍字节恒为 2（房主创建回包第 2 字节也是 2）。
    /// 4~7 号格留给客户端按所选战队渲染的对面 AI。
    /// </summary>
    public static byte DefaultTeam(byte gameType, int team1Count, int team2Count)
    {
        if (IsChallenger(gameType))
        {
            return 2;
        }
        if (!IsTeamGameType(gameType))
        {
            return 0;
        }
        return team2Count <= team1Count ? (byte)2 : (byte)1;
    }

    /// <summary>模式对应的赛道类型（客户端 track@zz.xml 的 gameType）；null 表示不限定。</summary>
    public static string TrackGameType(byte gameType)
    {
        if (IsFlagMode(gameType))
        {
            return "flag";
        }
        if (IsDeathMatch(gameType))
        {
            return "death";
        }
        if (gameType == RpItemTeam)
        {
            return "item";     // RP 道具：走道具赛道池
        }
        if (gameType == CrossoverIndi)
        {
            // 个人混战：必须有道具箱，所以只从 item 图里抽（官服那张是 fengshen_I01）。
            return "item";
        }
        if (IsChallenger(gameType))
        {
            // 挑战赛：对面是道具战队（aiCampaign 的 AiRider + SpecialAttack），必须走道具图。
            // 官服挑战赛抓包三局全是 gameType='item' 的图：
            //   moonhill_I04 月光之城 小镇铁路 / forest_I09 森林 藤蔓天桥 / moonhill_I01 月光之城 直角夜道
            // （用 Adler32_UNICODE(trackId) 还原 hash 得到，见 _work/rt_hash2.py）
            return "item";
        }
        return null;
    }

    /// <summary>模式显示名（日志用）。</summary>
    public static string Name(byte gameType) => gameType switch
    {
        FlagTeam => "夺旗赛(团队)",
        FlagIndividual => "夺旗赛(个人)",
        Challenger => "挑战者模式",
        DeathMatchIndividual => "死斗(个人)",
        DeathMatchTeam => "死斗(团队)",
        RpSpeedTeam => "组队竞速无限RP赛",
        RpItemTeam => "组队道具RP赛",        RpSpeedIndi => "个人竞速无限RP赛",
        RpItemIndi => "个人道具RP赛",
        _ => $"模式{gameType}"
    };
}
