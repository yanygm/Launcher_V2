using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Text.RegularExpressions;
using KartRider.IO.Packet;

namespace KartRider;

/// <summary>
/// 2026-12-25 正式版（按能力键）：改装界面 PrKart12RestictTuningSkill 的禁用列表。
///
/// 服务器回包里的固有禁用列表是“调校技能索引 idx”（1..21）。它不按车号硬编码，而是：
///   启动加载 item.kml 时，把每辆车的固有 itemEffect 解析为能力键（迅速逃脱、防御类型、
///   使用磁铁奖励、获得转换源）；再把能力键映射到占用同键的 12 代改装 skill idx。
/// 官服抓包直接实证：
///   1555海豚迅 [17]；1551粽子迅 [21]；1567鹊羽星梭 [14,16,17,20]。
/// 互斥：已选 skill16(group523 超盾) <-> 禁 skill20；已选 skill20(group533 警灯) <-> 禁 skill16。
/// 不看 SkillGrade：刚换上新技能还没加点时，互斥已经生效（抓包3/5）。
/// </summary>
internal static class Kart12TuningRestrictions
{
    internal const short TuneSkillShieldWaterFly = 10;
    internal const short TuneSkillShieldWaterBomb = 11;
    internal const short TuneSkillShieldDevil = 12;
    internal const short TuneSkillFiringMagnetGain = 14;
    internal const short TuneSkillBoosterToSuperShield = 16;
    internal const short TuneSkillWaterEscape = 17;
    internal const short TuneSkillWaterBombTransform = 18;
    internal const short TuneSkillRocketTransform = 19;
    internal const short TuneSkillBoosterToSiren = 20;
    internal const short TuneSkillBananaTransform = 21;

    // 官方抓包4：已占用槽成功换装 Normal 回10（kart12TuningData.xml 的 ethisSpanner=10）；
    // 抓包3/5：往未占用槽首次装技能回0。它不是错误/拒绝码。
    internal const short ChangeResultFirstAssign = 0;
    internal const short ChangeResultReplaced = 10;

    private static readonly ConcurrentDictionary<int, int[]> IntrinsicBlockedByKart = new();
    private static readonly Regex RocketTransformPattern = new Regex(
        @"将\s*\[导弹\](?:[，,、]\s*\[(?:随机导弹|追踪导弹)\])?\s*变更为", RegexOptions.Compiled);
    private static readonly Regex BoosterTransformPattern = new Regex(
        @"将\s*\[加速器\]\s*变更为", RegexOptions.Compiled);
    private static readonly Regex MagnetUseRewardPattern = new Regex(
        @"使用\s*\[磁铁\](?:[，,、]?\s*\[黄金磁铁\])?\s*时获得", RegexOptions.Compiled);

    /// <summary>
    /// 由 ClientItemRules.Load(item.kml) 对每个 itemCatId=3 的车辆调用一次。
    /// 同一辆车的 itemEffect 可同时命中多个能力键（例如鹊羽星梭：磁铁奖励14 + 加速器转换16/20 + 迅速逃脱17）。
    /// </summary>
    internal static void RegisterIntrinsicEffect(int kartId, string itemEffect)
    {
        var blocked = new SortedSet<int>();
        if (!string.IsNullOrWhiteSpace(itemEffect))
        {
            string effect = WebUtility.HtmlDecode(itemEffect);

            // 按子句判断防御能力，避免把“被水苍蝇攻击时获得X”误当成防御水苍蝇。
            foreach (string raw in effect.Split(new[] { '|', '。', '；', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string clause = raw.Trim();
                if (clause.Contains("防御"))
                {
                    // 12代 tunable TuneGroup 的 ability 键：511=2 水苍蝇，512=1 水炸弹类型，513=6 大魔王类型。
                    if (clause.Contains("水苍蝇")) blocked.Add(TuneSkillShieldWaterFly);
                    if (clause.Contains("水炸弹")) blocked.Add(TuneSkillShieldWaterBomb);
                    if (clause.Contains("大魔王")) blocked.Add(TuneSkillShieldDevil);
                }
                if (clause.Contains("迅速逃脱") && clause.Contains("水炸弹") && clause.Contains("水苍蝇"))
                {
                    blocked.Add(TuneSkillWaterEscape);
                }
            }

            // 获得即转换：按源道具能力键，不要求目标物品与改装目标完全相同。
            // 官服已证明“香蕉→弹性陷阱”会占用“香蕉→水地雷”的21号改装槽。
            if (Regex.IsMatch(effect, @"将\s*\[香蕉\]\s*变更为")) blocked.Add(TuneSkillBananaTransform);
            if (Regex.IsMatch(effect, @"将\s*\[水炸弹\]\s*变更为")) blocked.Add(TuneSkillWaterBombTransform);
            if (RocketTransformPattern.IsMatch(effect)) blocked.Add(TuneSkillRocketTransform);
            if (BoosterTransformPattern.IsMatch(effect))
            {
                // transform key 6;31：加速器的两个可选转换改装都会与固有加速器转换冲突。
                blocked.Add(TuneSkillBoosterToSuperShield);
                blocked.Add(TuneSkillBoosterToSiren);
            }

            // 使用磁铁奖励：firing key=5。官服抓包5的鹊羽星梭“使用磁铁→爱心加速器”占住14号改装槽。
            if (MagnetUseRewardPattern.IsMatch(effect)) blocked.Add(TuneSkillFiringMagnetGain);
        }
        IntrinsicBlockedByKart[kartId] = blocked.Count == 0 ? Array.Empty<int>() : new List<int>(blocked).ToArray();
    }

    internal static int[] GetIntrinsicBlockedSkills(short kartId)
    {
        return IntrinsicBlockedByKart.TryGetValue(kartId, out int[] blocked)
            ? (int[])blocked.Clone()
            : Array.Empty<int>();
    }

    internal static int[] GetSelectedConflictBlockedSkills(params short[] assignedSkills)
    {
        bool hasSuperShield = false;
        bool hasSiren = false;
        if (assignedSkills != null)
        {
            foreach (short skill in assignedSkills)
            {
                if (skill == TuneSkillBoosterToSuperShield) hasSuperShield = true;
                if (skill == TuneSkillBoosterToSiren) hasSiren = true;
            }
        }

        var blocked = new List<int>(2);
        // 已选超级盾牌 → 警灯不能选；已选警灯 → 超级盾牌不能选。
        if (hasSuperShield) blocked.Add(TuneSkillBoosterToSiren);
        if (hasSiren) blocked.Add(TuneSkillBoosterToSuperShield);
        if (blocked.Count == 2) blocked.Sort();
        return blocked.ToArray();
    }

    internal static int[] GetAllBlockedSkills(short kartId, params short[] assignedSkills)
    {
        var blocked = new SortedSet<int>();
        foreach (int skill in GetIntrinsicBlockedSkills(kartId)) blocked.Add(skill);
        foreach (int skill in GetSelectedConflictBlockedSkills(assignedSkills)) blocked.Add(skill);
        return new List<int>(blocked).ToArray();
    }

    /// <summary>
    /// 官方抓包4/5的换装状态机：换到不同技能时，旧技能的点数退回、新技能等级归0；
    /// 旧槽已被占用则结果值为10（Normal 换装费用），空槽首次装配为0。
    /// 若新旧技能相同，则视为原地不动，不改点数/等级。
    /// </summary>
    internal static void ComputeChangeState(
        short oldSkill, short oldGrade, short oldPoints, short newSkill,
        out short result, out short newGrade, out short newPoints)
    {
        bool replacingDifferentSkill = oldSkill != newSkill;
        bool replacedOccupiedSlot = replacingDifferentSkill && oldSkill != 0;
        result = replacedOccupiedSlot ? ChangeResultReplaced : ChangeResultFirstAssign;
        newGrade = replacingDifferentSkill ? (short)0 : oldGrade;
        short refundedGrade = replacedOccupiedSlot ? oldGrade : (short)0;
        newPoints = (short)(oldPoints + refundedGrade);
    }

    internal static void WriteRestrictReply(
        OutPacket oPacket, short kartId, short sn, int field, short skill1, short skill2, short skill3)
    {
        oPacket.WriteUShort((ushort)kartId);
        oPacket.WriteUShort((ushort)sn);

        int[] intrinsic = GetIntrinsicBlockedSkills(kartId);
        oPacket.WriteInt(intrinsic.Length);
        foreach (int skill in intrinsic) oPacket.WriteInt(skill);

        int[] selected = GetSelectedConflictBlockedSkills(skill1, skill2, skill3);
        oPacket.WriteInt(selected.Length);
        foreach (int skill in selected) oPacket.WriteInt(skill);

        oPacket.WriteInt(field);
    }
}
