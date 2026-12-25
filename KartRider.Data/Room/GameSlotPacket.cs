using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using ExcData;
using KartRider.IO.Packet;
using KartRider.Logging;
using Profile;

namespace KartRider;

public class SlotData
{

    private static readonly Random _random = new Random();

    public static void GameSlotPacket(SessionGroup Parent, InPacket iPacket)
    {
        int roomId = RoomManager.TryGetRoomId(Parent.UserNo);
        var room = RoomManager.GetRoom(roomId);
        if (room == null)
        {
            return;
        }

        Player player = RoomManager.GetPlayer(roomId, Parent.UserNo);
        int id = iPacket.ReadInt();
        uint item = iPacket.ReadUInt();
        byte type = iPacket.ReadByte();

        if (id == player.ID)
        {
            if (type <= 2) // 道具获取
            {
                byte[] segment = iPacket.ReadBytes(5);
                uint ts1 = iPacket.ReadUInt();
                uint ts2 = iPacket.ReadUInt();
                float x = iPacket.ReadFloat();
                float y = iPacket.ReadFloat();
                float z = iPacket.ReadFloat();
                short playerRank = iPacket.ReadShort();
                byte unk1 = iPacket.ReadByte();
                byte[] data2 = iPacket.ReadBytes(4);
                byte unk2 = iPacket.ReadByte();
                short skill2 = iPacket.ReadShort();
                byte[] data3 = iPacket.ReadBytes(21);
                uint id2 = iPacket.ReadUInt();
                uint ticks = iPacket.ReadUInt();

                // 防连吃：同一排道具箱最多吃 2 个（换排自动清零）。
                // 箱号 = segment 第 2~3 字节（小端），排 = 以 25 单位半径聚类的拾取坐标。
                if (type == 1 && segment[4] == 0xF0 && room.StartTicks != 0)
                {
                    int boxId = segment[1] | (segment[2] << 8);
                    if (!room.BoxRow.Allow(room.StartTicks, id, boxId, x, y, z))
                    {
                        Log.Debug($"[BoxRow] 丢弃 {Parent.Client.Nickname} 的连吃请求：箱 {boxId} @({x:F1},{y:F1},{z:F1})");
                        return;
                    }
                }

                // 按名次档位（人数+名次表）加权抽道具；已达稀有上限时排除天使/锁/闪电
                // 人数含 AI（带 AI 时按真实名次档位发道具）
                int playerCount = room.GetCount();
                int rank = ItemRule.ComputeRank(room, id, playerRank, playerCount);
                Log.Debug($"[ItemRule] 迷你赛档位：人数={playerCount} 客户端名次={playerRank} → 名次={rank} 档位={ItemRule.Group(playerCount, rank)}");
                bool rareCapped = room.RareCount(id) >= ItemRule.RareCapPerGame;
                // 迷你道具赛（组队地板赛）：客户端只认 5 种道具，走独立表。
                bool isMini = room.MiniItemMode;
                bool isAccel = room.MiniAccelMode;
                // 迷你赛：天使与力场各自上限 2 个，分别判断
                bool angelCapped = room.MiniRareCount(id, 11) >= ItemRule.RareCapPerGame;
                bool forceCapped = room.MiniRareCount(id, 25) >= ItemRule.RareCapPerGame;
                // 统一由服务端抽签（type=2 时 skill2 是“被切换的道具”，不能直接回给客户端）
                short excludeSkill = type == 2 ? skill2 : (short)0;
                // 2026-12-24 正式版：
                // 官服第二轮抓包 frame3269/3270 是「转换卡原道具6 → 先抽到6 → Gain转成18」。
                // 原道具若是当前生效 Gain 的源，先允许它在换卡抽签里出现；抽中后由下面的
                // TryRoll 决定是否转成不同道具。若改装没命中，再按旧规则排除原道具重抽，
                // 保证玩家不会看到“用了转换卡却没变化”。只改普通道具赛路径，迷你赛不动。
                bool allowOriginalForTune = false;
                if (type == 2 && excludeSkill != 0 && !isMini && !isAccel)
                {
                    var riderBeforeRoll = ProfileService.GetProfileConfig(Parent.Client.Nickname)?.RiderItem;
                    List<TuneEffect> tuneEffectsBeforeRoll = KartTuneTable.GetPlayerEffects(
                        Parent.Client.Nickname, riderBeforeRoll?.Set_Kart ?? 0, riderBeforeRoll?.Set_KartSN ?? 0);
                    foreach (TuneEffect effect in tuneEffectsBeforeRoll)
                    {
                        if (effect == null || effect.Kind != TuneEffectKind.Gain || effect.Prob <= 0 || effect.BoxOnly)
                        {
                            continue;
                        }
                        if (effect.TryGetTarget(excludeSkill, out short tunedBeforeRoll)
                            && tunedBeforeRoll > 0 && tunedBeforeRoll != excludeSkill)
                        {
                            allowOriginalForTune = true;
                            break;
                        }
                    }
                }
                short rollExcludeSkill = allowOriginalForTune ? (short)0 : excludeSkill;
                short rolled = isAccel
                    ? ItemRule.RollMiniAccel(playerCount, rank, rollExcludeSkill)
                    : (isMini
                        ? ItemRule.RollMini(playerCount, rank, angelCapped, forceCapped, rollExcludeSkill)
                        : ItemRule.Roll(room.GameType, playerCount, rank, rareCapped, rollExcludeSkill));
                short skill = rolled;
                bool tuneConverted = false;
                TuneEffect tuneGainHit = null;
                short tuneGainTo = 0;

                // ① 改装「获得即转换」仍按抽签原值 rolled 判定。先跑这一层，后续若换卡抽到原道具
                // 但改装没中，可以重新抽；反向地图替换/车词条/非法道具过滤仍会在其后执行。
                List<TuneEffect> tuneEffects = null;
                if (type == 1 || type == 2)
                {
                    var rider = ProfileService.GetProfileConfig(Parent.Client.Nickname)?.RiderItem;
                    tuneEffects = KartTuneTable.GetPlayerEffects(Parent.Client.Nickname, rider?.Set_Kart ?? 0, rider?.Set_KartSN ?? 0);
                    if (KartTuneTable.TryRoll(tuneEffects, rolled, TuneEffectKind.Gain, type == 1, out TuneEffect tuneHit, out short tuneTo))
                    {
                        skill = tuneTo;
                        tuneConverted = true;
                        tuneGainHit = tuneHit;
                        tuneGainTo = tuneTo;
                    }
                }

                if (type == 2 && allowOriginalForTune && rolled == excludeSkill && !tuneConverted)
                {
                    // 原道具只是多给了一次被改装置换的机会；没命中就恢复旧行为，排除原道具重抽。
                    Log.Debug($"[TuneCompat] {Parent.Client.Nickname} 换卡先抽到原道具 {excludeSkill} 但 Gain 未触发，排除原道具重抽");
                    rolled = ItemRule.Roll(room.GameType, playerCount, rank, rareCapped, excludeSkill);
                    skill = rolled;
                    tuneConverted = false;
                    tuneGainHit = null;
                    tuneGainTo = 0;
                    if (KartTuneTable.TryRoll(tuneEffects, rolled, TuneEffectKind.Gain, false, out TuneEffect tuneHit2, out short tuneTo2))
                    {
                        skill = tuneTo2;
                        tuneConverted = true;
                        tuneGainHit = tuneHit2;
                        tuneGainTo = tuneTo2;
                    }
                }

                if (excludeSkill != 0)
                {
                    Log.Debug($"[ItemRule] {Parent.Client.Nickname} 更换道具：原 {excludeSkill} → 抽中 {rolled} → 最终前 {skill}");
                }

                // ⓪ 反方向地图道具替换：大魔王(2) → R博士(23)。
                //    依据客户端 item/slot/transform@zz.xml 的 isReverse='true' 规则（100%）。
                //    只是一个“中间层”：换成 R博士之后，后面的改装 / transformByKart / 车词条
                //    看到的都是 23，而 23 不是任何规则的源道具，所以自然不会再被转换。
                if (type == 1 || type == 2)
                {
                    short reversed = ItemRule.ReverseConvert(rolled, RandomTrack.IsReverseTrack(room.trackTemp));
                    if (reversed != rolled)
                    {
                        Log.Info($"[Transform] 反向图 {Parent.Client.Nickname}：{rolled} → {reversed}");
                        skill = reversed;
                    }
                    if (tuneConverted)
                    {
                        skill = tuneGainTo;
                    }
                }

                // ② kart 自己的转换表（transformByKart）：开箱(type=1)和转换卡(type=2)都可用。
                //    用 skill 查表（不是抽签原值 rolled）：这张表是“获得某道具时变成什么”，
                //    而 ⓪ 已经把“获得的道具”改写过了——用 rolled 会让车 1511「僵尸阿哥 V1」
                //    的 大魔王→恶魔阿哥 把反向图的 R博士 顶回恶魔阿哥。改装命中时仍然不覆盖（改装优先）。
                //    仅明确写“获得道具箱时…”的 BoxOnly 行（6辆车共42条获取奖励）在type=2时被过滤；
                //    “获得道具时…”的随机奖励及其它定向转换都允许转换卡触发。
                if ((type == 1 || type == 2) && !tuneConverted)
                {
                    int itemKart = ProfileService.GetProfileConfig(Parent.Client.Nickname)?.RiderItem?.Set_Kart ?? 0;
                    ClientItemRules.Rule transformRule = null;
                    int transformProb = 0;
                    bool matched = itemKart != 0
                        && (type == 1
                            ? ClientItemRules.TryGetTransform(itemKart, skill, out transformRule, out transformProb)
                            : ClientItemRules.TryGetTransformOnCard(itemKart, skill, out transformRule, out transformProb));
                    if (matched
                        && Random.Shared.Next(100) < transformProb)
                    {
                        Log.Debug($"[Transform] {Parent.Client.Nickname} 车 {itemKart}：{skill} → {transformRule.To}（{transformProb}%）");
                        skill = transformRule.To;
                    }
                }

                // ③ 词条改写（纯文本规则：获得[X]时转换为[Y] / 将[X]变更为[Y]）：放在最后
                skill = GetItemSkill(Parent.Client.Nickname, skill);

                if (isAccel)
                {
                    // 个人加速赛：客户端只认 5 种道具；改装/词条转出别的 → 重抽，仍不行兜底
                    if (!ItemRule.IsAccelItem(skill))
                    {
                        short fixedItem = skill;
                        for (int attempt = 0; attempt < 3; attempt++)
                        {
                            fixedItem = ItemRule.RollMiniAccel(playerCount, rank, excludeSkill);
                            if (ItemRule.IsAccelItem(fixedItem)) break;
                        }
                        if (!ItemRule.IsAccelItem(fixedItem))
                        {
                            fixedItem = ItemRule.MiniAccelFallback(playerCount, rank);
                        }
                        Log.Debug($"[ItemRule] 加速赛非法道具 {skill} → {fixedItem}（{Parent.Client.Nickname}）");
                        skill = fixedItem;
                    }
                }
                else if (isMini)
                {
                    // 迷你赛：改装/词条可能把道具转成 5 种之外 → 重抽（用户要求允许词条，但非法道具必须纠正）
                    if (!ItemRule.IsMiniItem(skill))
                    {
                        short fixedItem = skill;
                        for (int attempt = 0; attempt < 3; attempt++)
                        {
                            fixedItem = ItemRule.RollMini(playerCount, rank, false, false, excludeSkill);
                            if (ItemRule.IsMiniItem(fixedItem)) break;
                        }
                        if (!ItemRule.IsMiniItem(fixedItem))
                        {
                            fixedItem = ItemRule.MiniFallback(playerCount, rank);
                        }
                        Log.Debug($"[ItemRule] 迷你赛非法道具 {skill} → {fixedItem}（{Parent.Client.Nickname}）");
                        skill = fixedItem;
                    }
                    // 天使 / 力场：各自每人每局最多 2 个；单个超限就重抽（只排除超限的那个）
                    if (ItemRule.IsMiniRare(skill))
                    {
                        bool overLimit = (skill == 11 && room.MiniRareCount(id, 11) >= ItemRule.RareCapPerGame)
                                      || (skill == 25 && room.MiniRareCount(id, 25) >= ItemRule.RareCapPerGame);
                        if (overLimit)
                        {
                            bool exAngel = room.MiniRareCount(id, 11) >= ItemRule.RareCapPerGame;
                            bool exForce = room.MiniRareCount(id, 25) >= ItemRule.RareCapPerGame;
                            short alt = skill;
                            for (int attempt = 0; attempt < 3; attempt++)
                            {
                                alt = ItemRule.RollMini(playerCount, rank, exAngel, exForce, excludeSkill);
                                if (!ItemRule.IsMiniRare(alt)) break;
                            }
                            if (ItemRule.IsMiniRare(alt))
                            {
                                alt = ItemRule.MiniFallback(playerCount, rank);
                            }
                            Log.Debug($"[ItemRule] 迷你赛稀有超限 {skill} → {alt}（{Parent.Client.Nickname}）");
                            skill = alt;
                        }
                        room.TryConsumeMiniRare(id, skill, ItemRule.RareCapPerGame);
                    }
                }
                else
                {
                    if (ItemRule.IsRare(skill) && !room.TryConsumeRare(id, ItemRule.AllowLimit(skill) > 0 ? ItemRule.AllowLimit(skill) : 2))
                    {
                        // 词条转换后变成稀有道具但名额已满：退回加速器
                        skill = ItemRule.Booster;
                    }

                    // 夺旗赛客户端只实现了 itemProb_flag 里的道具；车辆改装/词条可能把道具转成
                    // 香蕉、云、水炸弹等普通道具，直接下发会让客户端吃道具时闪退，这里强制改回加速器。
                    if (GameModes.IsFlagMode(room.GameType) && !ItemRule.IsFlagItem(skill))
                    {
                        Log.Info($"[ItemRule] 夺旗赛过滤非法道具 {skill} → {ItemRule.Booster}（{Parent.Client.Nickname}）");
                        skill = ItemRule.Booster;
                    }
                }
                // 注：抽签阶段已排除原道具（excludeSkill）。若改装/词条又把它转回原道具，
                // 说明这是玩家自己的词条/改装结果，按原样下发，不做二次重抽。

                // 2026-12-24 正式版：把真正命中的改装 ID 写进 type=1/2 的 data2 高16位。
                // 官服第二轮抓包：+4 type2 原6→最终18，data2 = 06 00 50 CC（低16原道具保留）。
                // 不再限定 6→18；任何 TuneEffectKind.Gain 命中且最终结果仍是词条目标，都用
                // 实际 GroupId*100+Level 生成。仅命中但目标被后续过滤改掉的，不写标记。
                byte[] responseData2 = data2;
                if (tuneConverted && tuneGainHit != null && tuneGainTo > 0 && skill == tuneGainTo
                    && TuneWireCompat.TryGetTuneId(tuneGainHit, out ushort gainTuneId))
                {
                    responseData2 = TuneWireCompat.BuildGainResponseData2(data2, gainTuneId);
                    Log.Info($"[TuneCompat] {Parent.Client.Nickname} Gain type={type} group={tuneGainHit.GroupId} level={tuneGainHit.Level} tuneId={gainTuneId} skill={skill} data2={Convert.ToHexString(data2)}->{Convert.ToHexString(responseData2)}");
                }
                using (OutPacket oPacket = new OutPacket("GameSlotPacket"))
                {
                    oPacket.WriteInt(id);
                    oPacket.WriteUInt(item);
                    oPacket.WriteByte(type);
                    oPacket.WriteBytes(segment);
                    oPacket.WriteUInt(ts1);
                    oPacket.WriteUInt(ts2);
                    oPacket.WriteFloat(x);
                    oPacket.WriteFloat(y);
                    oPacket.WriteFloat(z);
                    oPacket.WriteShort(skill);
                    oPacket.WriteByte(skill == 15 ? (byte)5 : (byte)1);   // 夺旗连发导弹(15)：官服给 5 发
                    oPacket.WriteBytes(responseData2);
                    oPacket.WriteByte(2);
                    oPacket.WriteShort(skill);
                    oPacket.WriteBytes(data3);
                    oPacket.WriteUInt(id2);
                    oPacket.WriteUInt(ticks);
                    MultyPlayer.BroadCast(roomId, oPacket);
                }
                return;
            }
            else if (type is 5 or 7 or 8 or 17)
            {
                // 个人夺旗：type5=捡起、type7=掉落（官服抓包实测字段）：
                //   +0 u32 发起者ID、+8 u8 type、+14 u32 捡起tick、type7 的 +22 u32 掉落tick
                // 只有个人夺旗要累计「持旗时长」；组队夺旗的 ModeScore 是夺旗次数（别掺秒数）
                if (room.GameType == GameModes.FlagIndividual)
                {
                    // ⚠ iPacket.ToArray() 里含最前面 4 字节包 ID，数据字段要整体 +4：
                    //   data[0..4]=发起者ID / data[8]=type / data[14]=捡起tick / type7 的 data[22]=掉落tick
                    //   → raw 偏移 = 4 / 12 / 18 / 26
                    byte[] raw = iPacket.ToArray();
                    if (raw.Length >= 30)
                    {
                        int who = BitConverter.ToInt32(raw, 4);
                        uint t1 = BitConverter.ToUInt32(raw, 18);
                        if (type == 5)
                        {
                            // 捡起：记下服务端时刻；结算时按服务端时钟补算这段还没掉落的时长
                            room.FlagPickupTicks[who] = Environment.TickCount64;
                        }
                        else if (type == 7)
                        {
                            uint t2 = BitConverter.ToUInt32(raw, 26);
                            room.FlagPickupTicks.TryRemove(who, out _);
                            int ms = (int)(t2 - t1);
                            if (ms > 0 && ms < 600000)
                            {
                                room.AddModeScore(who, ms / 1000);
                                Log.Debug($"[Flag] {who} 持旗 {ms} ms，累计 {room.ModeScore(who)}");
                            }
                        }
                    }
                }
                using (OutPacket oPacket = new OutPacket())
                {
                    oPacket.WriteBytes(iPacket.ToArray());
                    MultyPlayer.BroadCast(roomId, oPacket);
                }
                return;
            }
            else if (type is 9 or 12) // 9道具获得通知 12道具投掷/命中动画
            {
                using (OutPacket oPacket = new OutPacket())
                {
                    oPacket.WriteBytes(iPacket.ToArray());
                    MultyPlayer.BroadCast(roomId, oPacket, Parent.Client.Nickname);
                }

                return;
            }
            else if (type == 10) // 道具使用
            {
                byte uni = iPacket.ReadByte();
                byte success = iPacket.ReadByte();
                byte unk = iPacket.ReadByte();
                var skill = iPacket.ReadShort();
                if (success == 1 || success == 2)
                {
                    // 0) 客户端词条（"使用[X]时获得[Y]"）：直接来自 item.kml
                    int useKartId = ProfileService.GetProfileConfig(Parent.Client.Nickname)?.RiderItem?.Set_Kart ?? 0;
                    short clientBonus = 0;
                    bool handledByClient = useKartId != 0
                                           && ClientItemRules.TryOnUse(useKartId, skill, out clientBonus);
                    if (handledByClient && clientBonus != skill)
                    {
                        AddItemSkill(roomId, id, Parent, clientBonus);
                    }

                    // 12 代车改装：使用 X 时获得 Y（如 用磁铁获得加速器，组 521）
                    var riderOnUse = ProfileService.GetProfileConfig(Parent.Client.Nickname)?.RiderItem;
                    List<TuneEffect> tuneOnUse = KartTuneTable.GetPlayerEffects(Parent.Client.Nickname, riderOnUse?.Set_Kart ?? 0, riderOnUse?.Set_KartSN ?? 0);
                    if (KartTuneTable.TryRoll(tuneOnUse, skill, TuneEffectKind.FiringGain, false, out TuneEffect onUseHit, out short onUseTo)
                        && onUseTo != skill)
                    {
                        // 2026-12-24 正式版：额外发放的 type=10 按实际命中的 GroupId/Level 写 tuneId。
                        // 官服第二轮 +3 的 token=87CB（52103）；上一轮 +5 是 89CB（52105）。
                        // 该奖励直接下发，不再套一层 Gain（官服两次抓包的额外包结果都是6）。
                        if (TuneWireCompat.TryGetTuneId(onUseHit, out ushort onUseTuneId))
                        {
                            using (OutPacket tuneGrant = new OutPacket("GameSlotPacket"))
                            {
                                TuneWireCompat.WriteFiringGainGrant(tuneGrant, id, onUseTo, onUseTuneId);
                                Parent.Client.Send(tuneGrant);
                                BroadCast(roomId, id, Parent.Client.Nickname, onUseTo);
                            }
                            Log.Info($"[TuneCompat] {Parent.Client.Nickname} FiringGain group={onUseHit.GroupId} level={onUseHit.Level} tuneId={onUseTuneId} skill={onUseTo}");
                        }
                        else
                        {
                            AddItemSkill(roomId, id, Parent, onUseTo, applyTuneGainOnAcquire: false);
                        }
                    }

                    Log.Debug($"GameSlotPacket, Mapping. Skill = {skill}");
                }
                using (OutPacket oPacket = new OutPacket())
                {
                    oPacket.WriteBytes(iPacket.ToArray());
                    MultyPlayer.BroadCast(roomId, oPacket, Parent.Client.Nickname);
                }
                return;
            }
            else if (type == 16) // AI 使用道具（客户端代驱动挑战赛 AI 时上报，官服协议里没有这一档）
            {
                // 字段布局与 type=10 完全一致：[1B uni][1B success][1B unk][2B skill][…坐标…]，
                // 只是长度略长（尾部多 3 字节），所以直接原样转发，不做道具/词条处理
                // （AI 没有玩家的车词条，套用 Parent 的词条是错的）。
                //
                // 官服挑战赛的 AI 是服务端实体，AI 用道具时服务端直接广播 type=10，所以官服抓包里没有 16；
                // 私服 AI 由客户端渲染，AI 用道具/必杀技时由那台客户端上报 type=16。
                // 以前这里落到没有 else 的链尾被静默丢弃 → 另一台客户端看不到 AI 的攻击/必杀技。
                byte uni = iPacket.ReadByte();
                byte success = iPacket.ReadByte();
                byte unk = iPacket.ReadByte();
                short skill = iPacket.ReadShort();
                Log.Debug($"[Slot16] {Parent.Client.Nickname} 代 AI 上报使用道具 skill={skill} success={success}");
                using (OutPacket oPacket = new OutPacket())
                {
                    oPacket.WriteBytes(iPacket.ToArray());
                    MultyPlayer.BroadCast(roomId, oPacket, Parent.Client.Nickname);
                }
                return;
            }
            else if (type == 11) // 被道具攻击
            {
                var uni = iPacket.ReadByte();
                var skill = iPacket.ReadShort();

                // 0) 客户端词条（"被[X]攻击时获得[Y]"）：直接来自 item.kml
                int hitKartId = ProfileService.GetProfileConfig(Parent.Client.Nickname)?.RiderItem?.Set_Kart ?? 0;
                short clientBonus = 0;
                bool handledByClient = hitKartId != 0
                                       && ClientItemRules.TryOnAttacked(hitKartId, skill, out clientBonus);
                if (handledByClient && clientBonus != skill)
                {
                    AttackedSkill(roomId, id, Parent, type, uni, clientBonus);
                }

                // 12 代车改装：被 X 击中时获得 Y（如 受飞碟攻击获盾牌，组 514）
                var riderFired = ProfileService.GetProfileConfig(Parent.Client.Nickname)?.RiderItem;
                List<TuneEffect> tuneFired = KartTuneTable.GetPlayerEffects(Parent.Client.Nickname, riderFired?.Set_Kart ?? 0, riderFired?.Set_KartSN ?? 0);
                if (KartTuneTable.TryRoll(tuneFired, skill, TuneEffectKind.FiredGain, false, out TuneEffect firedHit, out short firedTo)
                    && firedTo != skill)
                {
                    // 2026-12-24 正式版：官服第二轮受飞碟→盾牌+5 是 type=11、偏移13..14=CD C8。
                    // 将实际命中的 tuneId 填进 AttackedSkill 原先为空的 WriteShort 占位。
                    if (TuneWireCompat.TryGetTuneId(firedHit, out ushort firedTuneId))
                    {
                        AttackedSkill(roomId, id, Parent, type, uni, firedTo, tuneId: firedTuneId);
                    }
                    else
                    {
                        AttackedSkill(roomId, id, Parent, type, uni, firedTo);
                    }
                }

                Log.Debug($"GameSlotPacket, Attacked. Skill = {skill}");
                return;
            }
        }
    }

    public static short GetItemSkill(string Nickname, short skill, bool applySkillMap = true)
    {
        if (!applySkillMap)
        {
            return skill;
        }

        // 0) 客户端词条（"将[X]变更为[Y]"）：直接来自 item.kml，优先于手写配置
        int clientKartId = ProfileService.GetProfileConfig(Nickname)?.RiderItem?.Set_Kart ?? 0;
        if (clientKartId != 0 && ClientItemRules.TryConvert(clientKartId, skill, out short clientMapped))
        {
            Log.Debug($"[KartRules] {Nickname} 卡丁车 {clientKartId}：道具 {skill} → {clientMapped}");
            return clientMapped;
        }

        return skill;
    }

    /// <summary>
    /// 仅保留给显式要求再次转换的调用方；正式版起默认不再对固有/额外奖励调用。
    /// 开箱/换卡抽到的源道具在主分支直接处理 Gain 改装。
    /// </summary>
    private static short ApplyTuneGainOnAcquire(string nickname, short item, string source)
    {
        if (item <= 0)
        {
            return item;
        }
        var rider = ProfileService.GetProfileConfig(nickname)?.RiderItem;
        List<TuneEffect> tuneEffects = KartTuneTable.GetPlayerEffects(nickname, rider?.Set_Kart ?? 0, rider?.Set_KartSN ?? 0);
        if (KartTuneTable.TryRoll(tuneEffects, item, TuneEffectKind.Gain, false, out TuneEffect tuneHit, out short tuneTo))
        {
            return tuneTo;
        }
        return item;
    }

    public static void AddItemSkill(int roomId, int id, SessionGroup Parent, short skill, byte probability = 100, bool applyTuneGainOnAcquire = false)
    {
        // 概率判断：不触发时直接返回，不发送数据包
        if (probability < 100 && _random.Next(100) >= probability)
        {
            Log.Debug($"[AddItemSkill] {Parent.Client.Nickname} 技能 {skill} 未触发（{probability}%）");
            return;
        }

        // 额外获得的道具已经是词条的目标，不能再被别的词条二次改写（否则会"给 A 却拿到 B"）
        skill = GetItemSkill(Parent.Client.Nickname, skill, applySkillMap: false);

        // 2026-12-24 正式版：额外奖励默认不再走 Gain 连锁。
        // 官服磁铁FiringGain给的都是加速器6；车辆固有/客户端词条的 OnUse、OnAttacked 奖励
        // 同样直接作为最终道具，只有开箱/换卡抽到的源道具才进入 Gain 改装。
        if (applyTuneGainOnAcquire)
        {
            skill = ApplyTuneGainOnAcquire(Parent.Client.Nickname, skill, "额外获得");
        }

        // 稀有道具名额（天使/锁/闪电）每局合计最多 2 个
        if (ItemRule.IsRare(skill))
        {
            GameRoom room = RoomManager.GetRoom(roomId);
            if (room == null || !room.TryConsumeRare(id, ItemRule.AllowLimit(skill) > 0 ? ItemRule.AllowLimit(skill) : 2))
            {
                Log.Debug($"[ItemRule] {Parent.Client.Nickname} 稀有道具已达上限，放弃额外获得 {skill}");
                return;
            }
        }

        using (OutPacket oPacket = new OutPacket("GameSlotPacket"))
        {
            oPacket.WriteInt(id);
            oPacket.WriteUInt(uint.MaxValue);
            oPacket.WriteByte(10);
            oPacket.WriteHexString("001000");
            oPacket.WriteShort(skill);
            oPacket.WriteByte(1);
            oPacket.WriteBytes(new byte[3]);
            oPacket.WriteByte(2);
            oPacket.WriteShort(skill);
            oPacket.WriteBytes(new byte[5]);
            Parent.Client.Send(oPacket);
            BroadCast(roomId, id, Parent.Client.Nickname, skill);
        }
    }

    public static void AttackedSkill(int roomId, int id, SessionGroup Parent, byte type, byte uni, short skill, byte probability = 100, ushort tuneId = 0, bool applyTuneGainOnAcquire = false)
    {
        // 概率判断：不触发时直接返回，不发送数据包
        if (probability < 100 && _random.Next(100) >= probability)
        {
            Log.Debug($"[AttackedSkill] {Parent.Client.Nickname} 技能 {skill} 未触发（{probability}%）");
            return;
        }

        // 额外获得的道具已经是词条的目标，不能再被别的词条二次改写（否则会"给 A 却拿到 B"）
        skill = GetItemSkill(Parent.Client.Nickname, skill, applySkillMap: false);

        // 2026-12-24 正式版：海豚迅固有“被水苍蝇/水炸弹攻击获得加速器”直接给6。
        // 官服 type=11 回复均为 skill=6、tuneId=0000；不再把固有奖励或FiredGain奖励
        // 送进 ApplyTuneGainOnAcquire 做第二次改装（否则6会被改成18或24）。
        if (applyTuneGainOnAcquire)
        {
            skill = ApplyTuneGainOnAcquire(Parent.Client.Nickname, skill, "被击中获得");
        }

        // 稀有道具名额（天使/锁/闪电）每局合计最多 2 个
        if (ItemRule.IsRare(skill))
        {
            GameRoom room = RoomManager.GetRoom(roomId);
            if (room == null || !room.TryConsumeRare(id, ItemRule.AllowLimit(skill) > 0 ? ItemRule.AllowLimit(skill) : 2))
            {
                Log.Debug($"[ItemRule] {Parent.Client.Nickname} 稀有道具已达上限，放弃被攻击获得 {skill}");
                return;
            }
        }

        using (OutPacket oPacket = new OutPacket("GameSlotPacket"))
        {
            TuneWireCompat.WriteFiredGainReply(oPacket, id, type, uni, skill, tuneId);
            Parent.Client.Send(oPacket);
            BroadCast(roomId, id, Parent.Client.Nickname, skill);
        }
        if (tuneId != 0)
        {
            Log.Info($"[TuneCompat] {Parent.Client.Nickname} FiredGain group={tuneId / 100} level={tuneId % 100} tuneId={tuneId} skill={skill} uni={uni}");
        }
    }

    public static void BroadCast(int roomId, int id, string Nickname, short skill, uint ticks = 0)
    {
        using (OutPacket oPacket = new OutPacket("GameSlotPacket"))
        {
            oPacket.WriteInt(id);
            oPacket.WriteUInt(uint.MaxValue);
            oPacket.WriteByte(1);
            oPacket.WriteByte(0);
            oPacket.WriteHexString("00 00 00 F0");
            oPacket.WriteUInt(ticks == 0 ? MultyPlayer.ConvertTick() : ticks);
            oPacket.WriteBytes(new byte[16]);
            oPacket.WriteShort(skill);
            oPacket.WriteByte(1);
            oPacket.WriteHexString("FF FF 00 00");
            oPacket.WriteByte(2);
            oPacket.WriteShort(skill);
            oPacket.WriteBytes(new byte[13]);
            oPacket.WriteHexString("00 00 00 F0 01 00 00 00");
            oPacket.WriteInt(id);
            oPacket.WriteUInt(ticks == 0 ? MultyPlayer.ConvertTick() : ticks);
            MultyPlayer.BroadCast(roomId, oPacket, Nickname);
        }
    }
}
