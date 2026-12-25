using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KartRider.Logging;
using Profile;

namespace KartRider;

/// <summary>
/// 从客户端 `zeta_/cn/shop/data/item.kml` 的 itemEffect 解析出的道具车词条规则。
///
/// 覆盖三类服务端需要参与的效果（防御/多发/逃脱由客户端自己处理）：
///   - 变更：`将[X]变更为[Y]`、`将[X]，[Z]变更为[Y]`、`将[X]系列道具变更为[Y]`、`一定概率将…`
///   - 使用后：`使用[X]时获得[Y]`、`使用[X]时一定概率获得[Y]`
///   - 被攻击：`被[X]攻击时获得[Y]`、`被[X]，[Z]攻击时一定概率获得[Y]`、`受到[X]攻击时获得[Y]`
///
/// 概率文案没有数值，按以下启发式解释（可在 Profile/V2KartRules.json 里覆盖）：
///   一定概率=100、极高=90、高=80、较低=30、低=20、默认=100
/// </summary>
public static class ClientItemRules
{
    public sealed class KartRule
    {
        public List<short> StartItems { get; } = new();
        public List<Rule> Convert { get; } = new();
        public List<Rule> OnUse { get; } = new();
        public List<Rule> OnAttacked { get; } = new();
    }

    public sealed class Rule
    {
        public short From { get; set; }
        public short To { get; set; }

        /// <summary>该条来自客户端规则表（fired2Gain / firing2Gain / transformByKart），属于权威数据。</summary>
        public bool FromClientTable { get; set; }

        /// <summary>只允许开箱(type=1)：中文明确写“获得道具箱时…获得[奖励]”的42条行，转换卡(type=2)不触发。</summary>
        public bool BoxOnly { get; set; }

        public int Probability { get; set; } = 100;
    }

    /// <summary>
    /// 道具别名唯一数据源（按目标 ID 分组）。
    /// English：客户端内部英文名/兼容别名，构建忽略大小写的精确索引；
    /// Localized：解析客户端中文 itemEffect 所需的正式名/旧同义词，构建 Ordinal 精确索引。
    /// 中文别名是运行时兼容数据；行尾中文注释仅用于阅读。
    /// </summary>
    private sealed record ItemAliasDefinition(short Id, string[] English, string[] Localized);

    private static readonly ItemAliasDefinition[] ItemAliasDefinitions =
    {
        // 云系列基础版使用旧ID，只接受英文表/数值ID精确命中。中文正式名与2版完全相同，
        // 客户端中文 itemEffect 没有版本信息，因此中文获取/转换别名统一登记在2版（114/115/116）。
        new(0, new[] { "cloud" }, Array.Empty<string>()), // 乌云（基础版；中文优先114）
        new(1, new[] { "darkCloud" }, Array.Empty<string>()), // 黑云（基础版；中文优先115）
        new(2, new[] { "devil" }, new[] { "大魔王" }), // 大魔王
        new(3, new[] { "ufo" }, new[] { "飞碟" }), // 飞碟
        new(4, new[] { "waterFly" }, new[] { "水苍蝇" }), // 水苍蝇
        new(5, new[] { "magnet" }, new[] { "磁铁" }), // 磁铁
        new(6, new[] { "booster" }, new[] { "加速器" }), // 加速器
        new(7, new[] { "rocket" }, new[] { "导弹" }), // 导弹
        new(8, new[] { "banana", "banana2" }, new[] { "香蕉", "香蕉皮" }), // 香蕉皮
        new(9, new[] { "waterBomb" }, new[] { "水炸弹" }), // 水炸弹
        new(10, new[] { "shield" }, new[] { "盾牌" }), // 盾牌
        new(11, new[] { "angel" }, new[] { "天使" }), // 天使
        new(12, new[] { "emp" }, new[] { "电磁波" }), // 电磁波
        new(13, new[] { "timeBomb" }, new[] { "定时水炸弹", "定时炸弹" }), // 定时水炸弹
        new(14, new[] { "teamBooster" }, new[] { "组队加速器" }), // 组队加速器
        new(15, new[] { "rocket5" }, new[] { "火箭炮" }), // 火箭炮
        new(16, new[] { "ghost" }, new[] { "幽灵" }), // 幽灵
        new(17, new[] { "mine" }, new[] { "地雷" }), // 地雷
        new(18, new[] { "superShield" }, new[] { "超级盾牌" }), // 超级盾牌
        new(19, new[] { "rollingBomb" }, new[] { "水柱炸弹" }), // 水柱炸弹
        new(23, new[] { "drrMine" }, new[] { "R博士" }), // R博士
        new(24, new[] { "siren" }, new[] { "警灯", "警笛" }), // 警灯
        new(25, new[] { "forceZone" }, new[] { "弹性陷阱" }), // 弹性陷阱
        new(26, new[] { "areaUfo" }, new[] { "宇宙航母" }), // 宇宙航母
        new(27, new[] { "infectedBomb" }, new[] { "毒性水炸弹", "毒水炸弹" }), // 毒性水炸弹
        new(28, new[] { "timeInfectedBomb" }, new[] { "定时毒性水炸弹", "毒性定时水炸弹" }), // 定时毒性水炸弹
        new(29, new[] { "rollingInfectedBomb" }, new[] { "捆绑毒性炸弹" }), // 捆绑毒性炸弹
        new(30, new[] { "cokeBomb", "timeCokeBomb", "cokeRocket", "cokeRocketWorldCup" }, new[] { "可口可乐", "可口可乐水炸弹", "可口可乐定时炸弹", "可口可乐导弹" }), // 可口可乐水炸弹 / 可口可乐定时炸弹 / 可口可乐导弹
        new(31, new[] { "animalBooster" }, new[] { "南瓜加速器", "小猪加速器", "心形加速器", "熊猫加速器", "爱心加速器", "狐尾加速器", "舞狮车加速器", "舞狮加速器", "超级加速器", "驯鹿加速器", "黄金加速器", "龙加速器", "龟龟加速器", "特殊加速器", "喵咪加速器", "猫头鹰加速器", "大头狗加速器", "跑鞋加速器", "金币加速器", "筋斗云加速器", "龙舟加速器", "金猪加速器", "水晶加速器", "碰碰车加速器", "超級加速器", "超级愤怒加速器", "狮王加速器", "凤凰加速器", "神龙加速器" }), // 特殊加速器
        new(32, new[] { "goldRocket", "goldRocketForBoss" }, new[] { "黄金导弹" }), // 黄金导弹
        new(33, new[] { "guideRocket" }, new[] { "追踪导弹" }), // 追踪导弹
        new(34, new[] { "snowBomb" }, new[] { "冰冻水炸弹", "冰冻炸弹" }), // 冰冻水炸弹
        new(35, new[] { "timeSnowBomb" }, new[] { "定时冰冻水炸弹" }), // 定时冰冻水炸弹
        new(36, new[] { "goldShield" }, new[] { "黄金护盾", "黄金盾牌" }), // 黄金盾牌
        new(37, new[] { "waterMine" }, new[] { "水地雷" }), // 水地雷
        new(38, new[] { "newDevil" }, new[] { "恶魔阿哥" }), // 恶魔阿哥
        new(43, new[] { "rainbowCloud" }, Array.Empty<string>()), // 星云（基础版；中文优先116）
        new(44, new[] { "pumpkinBomb" }, new[] { "南瓜水炸弹" }), // 南瓜水炸弹
        new(45, new[] { "duckMine" }, new[] { "丫丫炸弹" }), // 丫丫炸弹
        new(46, new[] { "oil" }, new[] { "废油弹" }), // 废油弹
        new(47, new[] { "prisonBomb" }, new[] { "铁网水炸弹" }), // 铁网水炸弹
        new(59, new[] { "devilFirst" }, new[] { "1号大魔王" }), // 1号大魔王
        new(60, new[] { "feverBooster" }, new[] { "Fever加速器" }), // Fever加速器
        new(73, new[] { "straightRocket" }, new[] { "飞行导弹", "巨型导弹" }), // 巨型导弹
        new(74, new[] { "waterBombForBoss" }, new[] { "电流水炸弹" }), // 电流水炸弹
        new(77, new[] { "f1PitBooster" }, new[] { "激进加速器" }), // 激进加速器
        new(81, new[] { "protectShield" }, new[] { "保护盾" }), // 保护盾
        new(82, new[] { "goldEggMine" }, new[] { "黄金蛋蛋弹" }), // 黄金蛋蛋弹
        new(83, new[] { "eggMine" }, new[] { "蛋蛋弹" }), // 蛋蛋弹
        new(84, new[] { "robbersEmp" }, new[] { "电磁脉冲弹" }), // 电磁脉冲弹
        new(85, new[] { "bigBanana" }, new[] { "巨型香蕉皮", "巨型香蕉" }), // 巨型香蕉皮
        new(86, new[] { "chaserRocket" }, new[] { "追击导弹" }), // 追击导弹
        new(87, new[] { "chaserBooster" }, new[] { "复仇加速器" }), // 复仇加速器
        new(99, new[] { "tigerRocket" }, new[] { "老虎导弹" }), // 老虎导弹
        new(101, new[] { "tigerGhost" }, new[] { "隐身" }), // 隐身
        new(102, new[] { "candyRocket" }, new[] { "糖果导弹" }), // 糖果导弹
        new(103, new[] { "superMagnet" }, new[] { "黄金磁铁" }), // 黄金磁铁
        new(104, new[] { "lockdownRocket" }, new[] { "电磁导弹" }), // 电磁导弹
        new(106, new[] { "sirenShield" }, new[] { "防护警灯" }), // 防护警灯
        new(107, new[] { "dinoEggRocket" }, new[] { "恐龙导弹" }), // 恐龙导弹
        new(108, new[] { "dinoClawRocket" }, new[] { "恐龙爪牙导弹" }), // 恐龙爪牙导弹
        new(109, new[] { "scanning" }, new[] { "透视镜" }), // 透视镜
        new(110, new[] { "slotLock" }, new[] { "道具锁", "锁" }), // 道具锁
        new(111, new[] { "thunderbolt" }, new[] { "闪电" }), // 闪电
        new(112, new[] { "snowman" }, new[] { "雪精灵" }), // 雪精灵
        new(113, new[] { "barricade" }, new[] { "路障" }), // 路障
        new(114, new[] { "cloud2" }, new[] { "乌云" }), // 乌云（中文获取优先2版）
        new(115, new[] { "darkCloud2" }, new[] { "黑云" }), // 黑云（中文获取优先2版）
        new(116, new[] { "rainbowCloud2" }, new[] { "星云" }), // 星云（中文获取优先2版）
        new(117, new[] { "blockRocket" }, new[] { "像素导弹" }), // 像素导弹
        new(118, new[] { "snowWaterFly" }, new[] { "冰冻水苍蝇" }), // 冰冻水苍蝇
        new(119, new[] { "infectedWaterFly" }, new[] { "毒性水苍蝇" }), // 毒性水苍蝇
        new(120, new[] { "waterbombFly" }, new[] { "定时水炸弹苍蝇" }), // 定时水炸弹苍蝇
        new(126, new[] { "foxTailRocket" }, new[] { "狐尾导弹" }), // 狐尾导弹
        new(127, new[] { "randomRocket" }, new[] { "随机导弹" }), // 随机导弹
        new(129, new[] { "springMine" }, new[] { "发条炸弹" }), // 发条炸弹
        new(130, new[] { "cogWheelMine" }, new[] { "锯齿地雷" }), // 锯齿地雷
        new(131, new[] { "deliveryRocket" }, new[] { "特快导弹" }), // 特快导弹
        new(132, new[] { "honeyBee" }, new[] { "蜜蜂" }), // 蜜蜂
        new(133, new[] { "giantRobot" }, new[] { "巨无霸" }), // 巨无霸
        new(134, new[] { "lionMaskRocket" }, new[] { "舞狮车导弹" }), // 舞狮车导弹
        new(135, new[] { "abyssBarricade" }, new[] { "龙卷风" }), // 龙卷风
        new(136, new[] { "pantherRocket" }, new[] { "黑豹导弹" }), // 黑豹导弹
        new(137, new[] { "talisman" }, new[] { "符咒" }), // 符咒
        new(139, new[] { "cashPlusRocket" }, new[] { "炫金导弹" }), // 炫金导弹
    };

    // 两个索引都从上面的唯一定义生成；保留各自匹配语义，不在调用点手工维护第二份名单。
    private static readonly Dictionary<string, short> EnglishToId = BuildEnglishIndex();
    private static readonly Dictionary<string, short> LocalizedAliasToId = BuildLocalizedIndex();
    // 客户端确实有ID=0的道具（基础版乌云 cloud）。不能再用0表示“未解析”，
    // 否则0号道具会被当成未知名静默跳过；内部统一用-1表示未命中。
    private const short InvalidItemId = -1;

    private static Dictionary<string, short> BuildEnglishIndex()
    {
        var index = new Dictionary<string, short>(StringComparer.OrdinalIgnoreCase);
        foreach (ItemAliasDefinition item in ItemAliasDefinitions)
            foreach (string alias in item.English)
                if (string.IsNullOrWhiteSpace(alias) || !index.TryAdd(alias, item.Id))
                    throw new InvalidOperationException($"英文道具别名为空或重复: {alias}");
        return index;
    }

    private static Dictionary<string, short> BuildLocalizedIndex()
    {
        var index = new Dictionary<string, short>(StringComparer.Ordinal);
        foreach (ItemAliasDefinition item in ItemAliasDefinitions)
            foreach (string alias in item.Localized)
                if (string.IsNullOrWhiteSpace(alias) || !index.TryAdd(alias, item.Id))
                    throw new InvalidOperationException($"中文道具别名冲突: {alias}");
        return index;
    }

    private static readonly Dictionary<int, KartRule> Rules = new Dictionary<int, KartRule>();
    /// <summary>读取 transformByKart：各车的“变更/转换”规则（含开箱转换），覆盖文本解析结果。</summary>
    private static readonly Dictionary<(int Kart, short From), Rule> TransformMap = new();
    private static readonly Dictionary<(int Kart, short From), Rule> FiredMap = new();
    private static readonly Dictionary<(int Kart, short From), Rule> FiringMap = new();

    /// <summary>
    /// transformByKart 中明确写“获得道具箱时…获得[奖励]”的行：按车辆登记其奖励目标ID。
    /// 这些行由8个左右常规道具分别以低概率变成同一奖励，只允许开箱(type=1)。
    /// 同车的其它目标（如正义V1的加速器→超级盾牌）不在此列，转换卡仍然可用。
    /// </summary>
    private static readonly Dictionary<int, short> BoxOnlyTransformRewards = new Dictionary<int, short>
    {
        [1395] = 36, // 塞贝克 V1：获得道具箱时高几率获得[黄金盾牌]
        [1405] = 6,  // 正义 V1：获得道具箱时一定几率获得[加速器]
        [1455] = 36, // 金兔 V1：获得道具箱时一定几率获得[黄金护盾]→goldShield
        [1462] = 6,  // 古代轿车 V1：获得道具箱时一定几率获得[加速器]
        [1479] = 6,  // 特快运送车 V1：获得道具箱时一定几率获得[加速器]
        [1487] = 36  // 黄金天马流星 V1：获得道具箱时一定几率获得[黄金盾牌]
    };

    public static int ApplyTransformByKart(System.Xml.Linq.XDocument doc, bool isOverride = false)
    {
        if (doc == null)
        {
            return 0;
        }
        if (!isOverride)
        {
            TransformMap.Clear();
        }
        int skipped = 0;
        int ignored = 0;
        foreach (System.Xml.Linq.XElement el in doc.Descendants("item"))
        {
            if (!int.TryParse((string)el.Attribute("kartId"), out int kartId))
            {
                continue;
            }
            string srcName = (string)el.Attribute("srcIdx") ?? "";
            string dstName = (string)el.Attribute("dstIdx") ?? "";
            if (IgnoredEnglish.Contains(srcName) || IgnoredEnglish.Contains(dstName))
            {
                ignored++;
                continue;
            }
            if (!TryResolveEnglish(srcName, out short from) || !TryResolveEnglish(dstName, out short to))
            {
                skipped++;
                continue;
            }
            int prob = ParseTableProbability((string)el.Attribute("probability"));
            if (from == to || prob <= 0)
            {
                skipped++;
                continue;
            }
            bool boxOnly = BoxOnlyTransformRewards.TryGetValue(kartId, out short reward) && to == reward;
            TransformMap[(kartId, from)] = new Rule { From = from, To = to, Probability = prob, BoxOnly = boxOnly };
        }

        // 只统计涉及车辆数：**不要**再把 transformByKart 的条目写进 rule.Convert。
        // transformByKart 同时供开箱(type=1)和转换卡(type=2)查询；仅 BoxOnly 的42条获取奖励行
        // 只由 TryGetTransform 在 type==1 使用，转换卡路径 TryGetTransformOnCard 会过滤掉。
        // rule.Convert 会被 GetItemSkill 无条件应用（type=1 / type=2 都会走），
        // 一旦双写进去，同一命中会被判定两次
        // （TryConvert 25% + TryGetTransform 25% → 实际 43.75%）。
        // 因此表规则仍只放 TransformMap，不复制进 Rules.Convert。
        return TransformMap.Select(kv => kv.Key.Kart).Distinct().Count();
    }

    /// <summary>
    /// 读取 fired2Gain：**被**指定道具击中后按概率获得另一个道具（覆盖文本解析结果）。
    /// 命名与语义经客户端数据核对：fired2Gain 的键是"被击中的道具"
    /// （例：纯白雷兽V1 firedItemIdx=magnet → gainItemIdx=thunderbolt，对应"被吸得雷10"）。
    /// </summary>
    public static int ApplyFired2Gain(System.Xml.Linq.XDocument doc, bool isOverride = false)
    {
        if (doc == null)
        {
            return 0;
        }
        if (!isOverride)
        {
            FiredMap.Clear();
        }
        foreach (System.Xml.Linq.XElement el in doc.Descendants("item"))
        {
            if (!int.TryParse((string)el.Attribute("kartId"), out int kartId))
            {
                continue;
            }
            if (!TryResolveEnglish((string)el.Attribute("firedItemIdx"), out short from)
                || !TryResolveEnglish((string)el.Attribute("gainItemIdx"), out short to))
            {
                continue;
            }
            int prob = ParseTableProbability((string)el.Attribute("probability"));
            if (from == to || prob <= 0)
            {
                continue;
            }
            FiredMap[(kartId, from)] = new Rule { From = from, To = to, Probability = prob, FromClientTable = true };
        }
        var byKart = FiredMap.GroupBy(kv => kv.Key.Kart).ToDictionary(g => g.Key, g => g.Select(kv => kv.Value).ToList());
        foreach (KeyValuePair<int, List<Rule>> kv in byKart)
        {
            if (!Rules.TryGetValue(kv.Key, out KartRule rule))
            {
                rule = new KartRule();
                Rules[kv.Key] = rule;
            }
            rule.OnAttacked.Clear();
            rule.OnAttacked.AddRange(kv.Value);
        }
        return byKart.Count;
    }

    /// <summary>
    /// 读取 firing2Gain：**使用**（发射）指定道具后按概率获得道具（覆盖文本解析结果）。
    /// 命名与语义经客户端数据核对：firing2Gain 的键是"自己用掉的道具"
    /// （例：黯泣V1 firingItemIdx=rocket → gainItemIdx=magnet，对应"用白炸得吸33"）。
    /// </summary>
    public static int ApplyFiring2Gain(System.Xml.Linq.XDocument doc, bool isOverride = false)
    {
        if (doc == null)
        {
            return 0;
        }
        if (!isOverride)
        {
            FiringMap.Clear();
        }
        foreach (System.Xml.Linq.XElement el in doc.Descendants("item"))
        {
            if (!int.TryParse((string)el.Attribute("kartId"), out int kartId))
            {
                continue;
            }
            if (!TryResolveEnglish((string)el.Attribute("firingItemIdx"), out short from)
                || !TryResolveEnglish((string)el.Attribute("gainItemIdx"), out short to))
            {
                continue;
            }
            int prob = ParseTableProbability((string)el.Attribute("probability"));
            // from == to 的条目要丢掉：否则「使用 X 获得 X」等于没生效
            if (from == to || prob <= 0)
            {
                continue;
            }
            FiringMap[(kartId, from)] = new Rule { From = from, To = to, Probability = prob, FromClientTable = true };
        }
        var byKart = FiringMap.GroupBy(kv => kv.Key.Kart).ToDictionary(g => g.Key, g => g.Select(kv => kv.Value).ToList());
        foreach (KeyValuePair<int, List<Rule>> kv in byKart)
        {
            if (!Rules.TryGetValue(kv.Key, out KartRule rule))
            {
                rule = new KartRule();
                Rules[kv.Key] = rule;
            }
            rule.OnUse.Clear();
            rule.OnUse.AddRange(kv.Value);
        }
        return byKart.Count;
    }

    /// <summary>查询指定车的“获得 from → 变成 to”规则。</summary>
    public static bool TryGetTransform(int kartId, short from, out Rule rule, out int probability)
    {
        rule = null;
        probability = 0;
        if (TransformMap.TryGetValue((kartId, from), out Rule hit))
        {
            rule = hit;
            probability = hit.Probability;
            return true;
        }
        return false;
    }

    /// <summary>
    /// 转换卡(type=2)查询车辆转换规则：普通定向转换和“获得道具时…”随机奖励都可用，
    /// 只有明确写“获得道具箱时…”的 BoxOnly 行不参与。
    /// </summary>
    public static bool TryGetTransformOnCard(int kartId, short from, out Rule rule, out int probability)
    {
        if (TryGetTransform(kartId, from, out rule, out probability) && !rule.BoxOnly)
        {
            return true;
        }
        rule = null;
        probability = 0;
        return false;
    }

    /// <summary>供外部（限制表）把英文名解析成 id。</summary>
    public static short ResolveName(string name)
    {
        return TryResolveEnglish(name, out short id) ? id : (short)0;
    }

    /// <summary>英文名精确查找；返回true时id可以是0（基础版乌云）。</summary>
    public static bool TryResolveName(string name, out short id)
    {
        return TryResolveEnglish(name, out id);
    }

    private static bool TryResolveEnglish(string name, out short id)
    {
        if (string.IsNullOrEmpty(name))
        {
            id = InvalidItemId;
            return false;
        }
        return EnglishToId.TryGetValue(name.Trim(), out id);
    }

    /// <summary>客户端表里存在、但实际没有对应道具的名字（不参与统计“跳过”）。</summary>
    private static readonly HashSet<string> IgnoredEnglish = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "rollingCokeBomb"
    };

    private static int _parsedKarts;
    private static bool _loaded;
    private static bool _enabled = true;

    public static bool IsLoaded => _loaded;

    public static bool Enabled => _enabled;

    public static void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        if (!enabled)
        {
            Log.Warn("[KartRules] 词条规则已在本次运行关闭（--no-kartrules）");
        }
    }

    private static readonly Regex StartRegex = new Regex(
        @"比赛开始时(?:可)?获得(.*?)中的(\d+)种", RegexOptions.Compiled);

    private static readonly Regex ConvertRegex = new Regex(
        @"(一定概率)?将((?:\[[^\]]+\][，,、]?\s*)+?)(?:系列道具)?(?:变更为|转换为|变为)\s*\[([^\]]+)\]", RegexOptions.Compiled);

    private static readonly Regex AcquireConvertRegex = new Regex(
        @"获得\s*((?:\[[^\]]+\][，,、]?\s*)+?)时转换为\s*\[([^\]]+)\]",
        RegexOptions.Compiled);

    private static readonly Regex OnUseRegex = new Regex(
        @"使用\s*\[([^\]]+)\]\s*时(一定概率|低概率|较低概率|高概率)?(?:获得|转换为|变为|变更为)\s*\[([^\]]+)\]", RegexOptions.Compiled);

    private static readonly Regex OnAttackedRegex = new Regex(
        @"(?:被|受到)\s*((?:\[[^\]]+\][，,、]?\s*)+?)攻击时(一定概率|低概率|较低概率|高概率|极高概率)?获得\s*\[([^\]]+)\]",
        RegexOptions.Compiled);

    /// <summary>解析 item.kml（UTF-16 文本）。启动时调用一次。</summary>
    public static void Load(byte[] kmlData)
    {
        if (kmlData == null || kmlData.Length < 2)
        {
            Log.Warn("[KartRules] item.kml 为空，跳过词条解析");
            return;
        }

        string text;
        try
        {
            text = kmlData[0] == 0xFF && kmlData[1] == 0xFE
                ? Encoding.Unicode.GetString(kmlData, 2, kmlData.Length - 2)
                : Encoding.Unicode.GetString(kmlData);
        }
        catch (Exception ex)
        {
            Log.Warn("[KartRules] item.kml 解码失败", ex);
            return;
        }

        // 本份文件的统计（同一份 item.kml 可能被多个分包各带一份，累计值会把人误导成"规则翻倍"）
        int plainKarts = 0;
        int plainRules = 0;

        lock (Rules)
        {
            // 不能 Clear：item.kml 位于 rho5，item/slot 的规则表位于 rho，
            // 遍历顺序上表一定先到；清空会把已加载的表规则整体冲掉。
            // （v99/v2 的"黯泣V1 使用导弹不触发、货拉拉 迅 必定获得"根因就在这一行。）

            foreach (Match m in Regex.Matches(text, @"<item\b[^>]*?/>"))
            {
                string node = m.Value;
                // 只解析卡丁车（itemCatId=3）：部件的 itemEffect 也会带方括号，混进来会污染名称表
                if (node.IndexOf("itemCatId='3'", StringComparison.Ordinal) < 0)
                {
                    continue;
                }
                Match idMatch = Regex.Match(node, @"itemId='(\d+)'");
                Match effectMatch = Regex.Match(node, @"itemEffect='([^']*)'");
                if (!idMatch.Success || !effectMatch.Success)
                {
                    continue;
                }
                string effect = effectMatch.Groups[1].Value;
                if (!int.TryParse(idMatch.Groups[1].Value, out int kartId))
                {
                    continue;
                }

                // 2026-12-25 正式版：同时从同一份权威 item.kml 提取12代改装固有冲突能力键，
                // 不再在 Restict 处理器里按车号硬编码。
                Kart12TuningRestrictions.RegisterIntrinsicEffect(kartId, effect);

                KartRule rule = effect.IndexOf('[') >= 0 ? Parse(kartId, effect) : ParsePlainText(kartId, effect, ref plainRules);
                if (rule != null)
                {
                    if (!Rules.TryGetValue(kartId, out KartRule existing))
                    {
                        Rules[kartId] = rule;
                    }
                    else
                    {
                        // 客户端表是权威数据：表里已有的类别一律保留，只补表里没有的类别
                        if (existing.Convert.Count == 0)
                        {
                            existing.Convert.AddRange(rule.Convert);
                        }
                        if (existing.OnUse.Count == 0)
                        {
                            existing.OnUse.AddRange(rule.OnUse);
                        }
                        if (existing.OnAttacked.Count == 0)
                        {
                            existing.OnAttacked.AddRange(rule.OnAttacked);
                        }
                        foreach (short startItem in rule.StartItems)
                        {
                            if (!existing.StartItems.Contains(startItem))
                            {
                                existing.StartItems.Add(startItem);
                            }
                        }
                    }

                    if (effect.IndexOf('[') < 0)
                    {
                        plainKarts++;
                    }
                }
            }

            _parsedKarts = Rules.Count;
            _loaded = true;
        }

        if (plainKarts > 0)
        {
            Log.Debug($"[KartRules] 本份 item.kml：纯文本词条 {plainKarts} 辆，解析出 {plainRules} 条规则");
        }

        Log.Info($"[KartRules] 已从客户端解析 {_parsedKarts} 辆道具车词条");
    }

    /// <summary>
    /// 纯文本词条解析（老车）：没有 [] 分隔，靠关键词 + 名字最长匹配。
    /// 支持：受到X攻击时获得Y / 使用X时获得|变更为Y / 将X变更为Y / 获得X变更为Y / 发射X / 比赛开始获得X。
    /// ruleCount 只统计本次 Load 里这份文件解析出的条目数（调用方传入局部变量）。
    /// </summary>
    private static KartRule ParsePlainText(int kartId, string effect, ref int ruleCount)
    {
        var rule = new KartRule();
        bool any = false;

        string[] clauses = effect.Split(new[] { '|', '。', '；', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawClause in clauses)
        {
            string clause = rawClause.Trim();
            if (clause.Length == 0)
            {
                continue;
            }

            int probability = ExtractProbability(clause);

            // 踩到/碰到 X 时获得 Y（例：踩到香蕉皮 100% 获得加速器）
            if ((clause.Contains("踩到") || clause.Contains("碰到")) && clause.Contains("获得"))
            {
                string trigger = clause.Contains("踩到") ? "踩到" : "碰到";
                string fromPart = Between(clause, trigger, "时");
                if (fromPart.Length == 0)
                {
                    fromPart = Between(clause, trigger, "获得");
                }
                string toPart = After(clause, "获得");
                foreach (short from in ResolveNamesIn(fromPart))
                {
                    foreach (short to in ResolveNamesIn(toPart))
                    {
                        if (from != to && !HasOnAttacked(rule, from, to))
                        {
                            rule.OnAttacked.Add(new Rule { From = from, To = to, Probability = probability });
                            any = true;
                            ruleCount++;
                        }
                    }
                }
                continue;
            }
            // 受到[X]攻击时获得[Y]
            if (clause.Contains("受到") && clause.Contains("攻击") && clause.Contains("获得"))
            {
                string fromPart = Between(clause, "受到", "攻击");
                string toPart = After(clause, "获得");
                foreach (short from in ResolveNamesIn(fromPart))
                {
                    foreach (short to in ResolveNamesIn(toPart))
                    {
                        if (from != to && !HasOnAttacked(rule, from, to))
                        {
                            rule.OnAttacked.Add(new Rule { From = from, To = to, Probability = probability });
                            any = true;
                            ruleCount++;
                        }
                    }
                }
                continue;
            }

            // 使用 X 时 获得/变更为 Y
            if (clause.Contains("使用") && (clause.Contains("获得") || clause.Contains("变更为") || clause.Contains("转换为")))
            {
                string fromPart = Between(clause, "使用", "时");
                if (fromPart.Length == 0)
                {
                    fromPart = Between(clause, "使用", "获得");
                }
                string toPart = clause.Contains("变更为") ? After(clause, "变更为")
                              : clause.Contains("转换为") ? After(clause, "转换为")
                              : After(clause, "获得");
                foreach (short from in ResolveNamesIn(fromPart))
                {
                    foreach (short to in ResolveNamesIn(toPart))
                    {
                        if (from != to && !HasOnUse(rule, from, to))
                        {
                            rule.OnUse.Add(new Rule { From = from, To = to, Probability = probability });
                            any = true;
                            ruleCount++;
                        }
                    }
                }
                continue;
            }

            // 将 X 变更为 Y / 获得 X 变更为 Y
            // 老文案会用“转换成”或“强化成为/强化为 X加速器”。只在目标解析为31（车辆专属加速器）
            // 时补认：其余带“转换成”的标准道具转换已由权威的 transformByKart 表提供，
            // 不能再生成一条不同概率的文本规则。
            string exclusiveBoosterMarker = clause.Contains("强化成为") ? "强化成为"
                : clause.Contains("强化为") ? "强化为"
                : clause.Contains("转换成") ? "转换成" : "";
            bool boostsToExclusiveAccelerator = exclusiveBoosterMarker.Length > 0
                && ResolveNamesIn(After(clause, exclusiveBoosterMarker)).Contains((short)31);
            if (clause.Contains("变更为") || clause.Contains("转换为") || boostsToExclusiveAccelerator || clause.Contains("变为"))
            {
                string marker = boostsToExclusiveAccelerator ? exclusiveBoosterMarker
                    : clause.Contains("变更为") ? "变更为" : clause.Contains("转换为") ? "转换为" : "变为";
                int idx = clause.IndexOf(marker, StringComparison.Ordinal);
                string fromPart = LeftOfLastItem(clause.Substring(0, idx));
                string toPart = After(clause, marker);
                // 只对本分支新补认的专属加速器几率生效，保持既有标准道具文本规则的行为不变。
                int exclusiveBoosterProbability = boostsToExclusiveAccelerator
                    ? (clause.Contains("一定几率") || clause.Contains("一定的概率") ? 30 : ExtractProbability(clause))
                    : 100;
                foreach (short from in ResolveNamesIn(fromPart))
                {
                    foreach (short to in ResolveNamesIn(toPart))
                    {
                        if (from != to && rule.Convert.All(r => r.From != from || r.To != to))
                        {
                            rule.Convert.Add(new Rule { From = from, To = to, Probability = exclusiveBoosterProbability });
                            any = true;
                            ruleCount++;
                        }
                    }
                }
                continue;
            }

            // 比赛开始获得 X
            if (clause.Contains("比赛开始") && clause.Contains("获得"))
            {
                foreach (short to in ResolveNamesIn(After(clause, "获得")))
                {
                    if (!rule.StartItems.Contains(to))
                    {
                        rule.StartItems.Add(to);
                        any = true;
                        ruleCount++;
                    }
                }
                continue;
            }

            // 发射 X（等于使用该道具）
            if (clause.Contains("发射"))
            {
                foreach (short to in ResolveNamesIn(After(clause, "发射")))
                {
                    if (!rule.StartItems.Contains(to))
                    {
                        rule.StartItems.Add(to);
                        any = true;
                        ruleCount++;
                    }
                }
            }
        }

        return any ? rule : null;
    }

    private static bool HasOnAttacked(KartRule rule, short from, short to)
    {
        return rule.OnAttacked.Any(r => r.From == from && r.To == to);
    }

    private static bool HasOnUse(KartRule rule, short from, short to)
    {
        return rule.OnUse.Any(r => r.From == from && r.To == to);
    }

    /// <summary>
    /// 只追加尚不存在的 (From → To) 规则：同一份 item.kml 里的重复词条、
    /// 以及数据里重复出现的 item.kml 文件，都不会在 List 里留下第二份相同条目。
    /// </summary>
    private static bool AddUnique(List<Rule> target, short from, short to, int probability, bool fromClientTable = false)
    {
        foreach (Rule exist in target)
        {
            if (exist.From == from && exist.To == to)
            {
                return false;
            }
        }
        target.Add(new Rule { From = from, To = to, Probability = probability, FromClientTable = fromClientTable });
        return true;
    }

    /// <summary>把文本里出现的道具名全部解析成 id（最长匹配，避免"水炸弹"吃掉"毒性水炸弹"）。</summary>
    private static List<short> ResolveNamesIn(string text)
    {
        var result = new List<short>();
        if (string.IsNullOrEmpty(text))
        {
            return result;
        }
        foreach (string name in LocalizedAliasToId.Keys.OrderByDescending(n => n.Length))
        {
            if (text.Contains(name))
            {
                short id = LocalizedAliasToId[name];
                if (id != InvalidItemId && !result.Contains(id))
                {
                    result.Add(id);
                }
                text = text.Replace(name, "\u0001");
            }
        }
        return result;
    }

    private static int ExtractProbability(string clause)
    {
        Match m = Regex.Match(clause, @"(\d{1,3})\s*%");
        if (m.Success && int.TryParse(m.Groups[1].Value, out int percent))
        {
            return Math.Clamp(percent, 1, 100);
        }
        if (clause.Contains("较高概率"))
        {
            return 50;
        }
        if (clause.Contains("高概率"))
        {
            return 70;
        }
        if (clause.Contains("一定概率") || clause.Contains("有一定概率"))
        {
            return 30;
        }
        return 100;
    }

    private static string Between(string text, string start, string end)
    {
        int i = text.IndexOf(start, StringComparison.Ordinal);
        if (i < 0)
        {
            return "";
        }
        i += start.Length;
        int j = text.IndexOf(end, i, StringComparison.Ordinal);
        return j < 0 ? text.Substring(i) : text.Substring(i, j - i);
    }

    private static string After(string text, string marker)
    {
        int i = text.IndexOf(marker, StringComparison.Ordinal);
        return i < 0 ? "" : text.Substring(i + marker.Length);
    }

    /// <summary>取"变更为"之前最后一个道具名开始的片段。</summary>
    private static string LeftOfLastItem(string text)
    {
        // 先按长度从长到短认领片段，已被长名称覆盖的短名（如“超级盾牌”里的“盾牌”）不能再移动左边界。
        var hits = new List<(int Start, int Length)>();
        foreach (string name in LocalizedAliasToId.Keys.OrderByDescending(n => n.Length))
        {
            int idx = text.LastIndexOf(name, StringComparison.Ordinal);
            if (idx < 0) continue;
            if (hits.Any(hit => idx >= hit.Start && idx + name.Length <= hit.Start + hit.Length)) continue;
            hits.Add((idx, name.Length));
        }
        return hits.Count == 0 ? text : text.Substring(hits.Max(hit => hit.Start));
    }

    private static KartRule Parse(int kartId, string effect)
    {
        KartRule rule = new KartRule();
        bool any = false;

        // 统一分隔符，便于正则
        effect = effect.Replace("&#xA;", "|").Replace("\n", "|");
        foreach (string rawPart in effect.Split('|'))
        {
            string part = rawPart.Trim();
            if (part.Length == 0)
            {
                continue;
            }

            // 防御/免疫类由客户端判定，不参与服务端规则，也不统计其中的道具名
            if (part.Contains("防御"))
            {
                continue;
            }

            // 获得[X]时转换为[Y]：拿到手就变成另一个道具，等价于变更
            Match acquire = AcquireConvertRegex.Match(part);
            if (acquire.Success)
            {
                short acquireTo = Resolve(acquire.Groups[2].Value);
                if (acquireTo != InvalidItemId)
                {
                    foreach (Match fromName in Regex.Matches(acquire.Groups[1].Value, @"\[([^\]]+)\]"))
                    {
                        foreach (short from in ResolveMany(fromName.Groups[1].Value))
                        {
                            if (from != acquireTo)
                            {
                                any |= AddUnique(rule.Convert, from, acquireTo, 100);
                            }
                        }
                    }
                }
                continue;
            }

            Match convert = ConvertRegex.Match(part);
            if (convert.Success)
            {
                short to = Resolve(convert.Groups[3].Value);
                if (to != InvalidItemId)
                {
                    int prob = convert.Groups[1].Success ? 100 : 100;
                    foreach (Match fromName in Regex.Matches(convert.Groups[2].Value, @"\[([^\]]+)\]"))
                    {
                        foreach (short from in ResolveMany(fromName.Groups[1].Value))
                        {
                            if (from != to)
                            {
                                any |= AddUnique(rule.Convert, from, to, prob);
                            }
                        }
                    }
                }
                continue;
            }

            Match onUse = OnUseRegex.Match(part);
            if (onUse.Success)
            {
                short from = Resolve(onUse.Groups[1].Value);
                short to = Resolve(onUse.Groups[3].Value);
                if (from != InvalidItemId && to != InvalidItemId)
                {
                    any |= AddUnique(rule.OnUse, from, to, ParseProbability(onUse.Groups[2].Value));
                }
                continue;
            }

            Match attacked = OnAttackedRegex.Match(part);
            if (attacked.Success)
            {
                short to = Resolve(attacked.Groups[3].Value);
                if (to != InvalidItemId)
                {
                    int prob = ParseProbability(attacked.Groups[2].Value);
                    foreach (Match fromName in Regex.Matches(attacked.Groups[1].Value, @"\[([^\]]+)\]"))
                    {
                        foreach (short from in ResolveMany(fromName.Groups[1].Value))
                        {
                            any |= AddUnique(rule.OnAttacked, from, to, prob);
                        }
                    }
                }
                continue;
            }

            Match start = StartRegex.Match(part);
            if (start.Success)
            {
                foreach (Match name in Regex.Matches(start.Groups[1].Value, @"\[([^\]]+)\]"))
                {
                    short id = Resolve(name.Groups[1].Value);
                    if (id != InvalidItemId && !rule.StartItems.Contains(id))
                    {
                        rule.StartItems.Add(id);
                    }
                }
                if (rule.StartItems.Count > 0)
                {
                    any = true;
                }
            }
        }

        return any ? rule : null;
    }

    private static short Resolve(string name)
    {
        string key = name.Trim();
        if (LocalizedAliasToId.TryGetValue(key, out short id))
        {
            return id;
        }
        return InvalidItemId;
    }

    /// <summary>把 "水苍蝇/水炸弹" 这类组合名拆成多个 id。</summary>
    private static List<short> ResolveMany(string name)
    {
        var ids = new List<short>(2);
        foreach (string piece in name.Split('/'))
        {
            short id = Resolve(piece);
            if (id != InvalidItemId && !ids.Contains(id))
            {
                ids.Add(id);
            }
        }
        return ids;
    }

    /// <summary>规则表的 probability 可能是单值或逗号多值；多值时取最后一项（如 50,80 → 80）。</summary>
    private static int ParseTableProbability(string raw, int fallback = 100)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }
        string[] parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length > 0 && int.TryParse(parts[^1], out int last) ? last : fallback;
    }

    private static int ParseProbability(string word)
    {
        switch (word)
        {
            case "一定概率": return 100;
            case "极高概率":
            case "非常高的概率": return 90;
            case "高概率": return 80;
            case "较低概率": return 30;
            case "低概率": return 20;
            default: return 100;
        }
    }

    public static bool TryGet(int kartId, out KartRule rule)
    {
        return Rules.TryGetValue(kartId, out rule);
    }

    /// <summary>随机判定：返回 true 表示本次应该按词条生效。</summary>
    private static bool Roll(int probability)
    {
        return probability >= 100 || Random.Shared.Next(100) < probability;
    }

    public static bool TryConvert(int kartId, short itemId, out short target)
    {
        target = itemId;
        if (!Rules.TryGetValue(kartId, out KartRule rule))
        {
            return false;
        }
        foreach (Rule r in rule.Convert)
        {
            if (r.From == itemId && r.To != itemId && Roll(r.Probability))
            {
                target = r.To;
                return true;
            }
        }
        return false;
    }

    public static bool TryOnUse(int kartId, short itemId, out short target)
    {
        target = itemId;
        if (!Rules.TryGetValue(kartId, out KartRule rule))
        {
            return false;
        }
        foreach (Rule r in rule.OnUse)
        {
            if (r.From == itemId && r.To != itemId && Roll(r.Probability))
            {
                target = r.To;
                return true;
            }
        }
        return false;
    }

    public static bool TryOnAttacked(int kartId, short itemId, out short target)
    {
        target = itemId;
        if (!Rules.TryGetValue(kartId, out KartRule rule))
        {
            return false;
        }
        foreach (Rule r in rule.OnAttacked)
        {
            if (r.From == itemId && r.To != itemId && Roll(r.Probability))
            {
                target = r.To;
                return true;
            }
        }
        return false;
    }

    private static void MergeFromJson(List<Rule> target, List<Rule> source)
    {
        foreach (Rule r in source)
        {
            Rule exist = target.FirstOrDefault(x => x.From == r.From && x.To == r.To);
            if (exist == null)
            {
                target.Add(r);
            }
            else if (!exist.FromClientTable)
            {
                // 文本来源的条目允许用 JSON 改概率；表来源的不动
                exist.Probability = r.Probability;
            }
        }
    }

    /// <summary>启动日志用：统计各类规则数量。</summary>
    public static void LogSummary()
    {
        int convert = 0, onUse = 0, onAttacked = 0, start = 0;
        foreach (KartRule rule in Rules.Values)
        {
            convert += rule.Convert.Count;
            onUse += rule.OnUse.Count;
            onAttacked += rule.OnAttacked.Count;
            if (rule.StartItems.Count > 0)
            {
                start++;
            }
        }
        Log.Debug($"[KartRules] 变更 {convert} 条 / 使用后 {onUse} 条 / 被攻击 {onAttacked} 条 / 开局 {start} 辆");
    }
}
