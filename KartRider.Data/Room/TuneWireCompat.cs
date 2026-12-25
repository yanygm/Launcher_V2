using System;
using KartRider.IO.Packet;

namespace KartRider;

/// <summary>
/// 2026-12-25 正式版：官服大改车回包兼容（动态 tuneId 继续沿用）。
///
/// 客户端 enchantCatalog.xml：tuneId = tuneGroupId * 100 + tuneLevel。
/// 官服两次抓包已实证：
///   Gain(523,+4/+5)、FiringGain(521,+3/+5)、FiredGain(514,+5) 都写这个 u16（小端）。
/// </summary>
internal static class TuneWireCompat
{
    internal const int TuneIdScale = 100;
    internal const ushort MaxTuneId = ushort.MaxValue;

    // 上一轮已经让客户端实际弹出提示的 FiringGain 外壳；等级只改偏移16..17的 tuneId。
    // item / 偏移9 在不同官服对局中会变化（+5抓包为4F/01，+3抓包为8C/03），语义尚未确定。
    private const uint FiringGainItemMarker = 0x0000004F;
    private const byte FiringGainLead = 0x01;

    internal static bool TryGetTuneId(TuneEffect effect, out ushort tuneId)
    {
        tuneId = 0;
        if (effect == null || effect.GroupId <= 0 || effect.Level <= 0)
        {
            return false;
        }

        int value = effect.GroupId * TuneIdScale + effect.Level;
        if (value <= 0 || value > MaxTuneId)
        {
            return false;
        }
        tuneId = (ushort)value;
        return true;
    }

    /// <summary>
    /// type=1/2 的 GameSlotPacket data2（去 Opcode 后偏移37..40）：
    /// 低16位保留原道具/占位，高16位写命中的 tuneId。
    /// 官服实证：+5 type1 为 FF FF 51 CC；+4 type2 为 06 00 50 CC。
    /// </summary>
    internal static byte[] BuildGainResponseData2(byte[] originalData2, ushort tuneId)
    {
        if (originalData2 == null || originalData2.Length < 4)
        {
            throw new ArgumentException("GameSlotPacket data2 至少需要4字节", nameof(originalData2));
        }

        byte[] response = (byte[])originalData2.Clone();
        response[0] = originalData2[0];
        response[1] = originalData2[1];
        response[2] = (byte)(tuneId & 0xFF);
        response[3] = (byte)(tuneId >> 8);
        return response;
    }

    /// <summary>
    /// FiringGain 的额外本地定向 GameSlotPacket(type=10)，去 Opcode 后共26字节。
    /// 官服 +5：04 000000 4F000000 0A 01 1000 0600 01 FF 89CB 02 0600 0000000000
    /// 官服 +3：00 000000 8C000000 0A 03 1000 0600 01 FF 87CB 02 0600 0000000000
    /// 外壳中 item/首字节会随对局而变；此处沿用上一轮客户端已确认可弹提示的外壳，
    /// tuneId 两字节（偏移16..17）按实际命中的 GroupId/Level 动态填写。
    /// </summary>
    internal static void WriteFiringGainGrant(OutPacket oPacket, int id, short targetSkill, ushort tuneId)
    {
        oPacket.WriteInt(id);
        oPacket.WriteUInt(FiringGainItemMarker);
        oPacket.WriteByte(10);                 // GameSlotPacket type=10
        oPacket.WriteByte(FiringGainLead);
        oPacket.WriteHexString("1000");
        oPacket.WriteShort(targetSkill);       // 第一处结果
        oPacket.WriteByte(0x01);
        oPacket.WriteByte(0xFF);               // 两次官服抓包的共同前缀
        oPacket.WriteUShort(tuneId);           // 偏移16..17：groupId*100+level
        oPacket.WriteByte(0x02);
        oPacket.WriteShort(targetSkill);       // 第二处结果
        oPacket.WriteBytes(new byte[5]);
    }

    /// <summary>
    /// FiredGain 的本地定向 GameSlotPacket(type=11)，去 Opcode 后共23字节。
    /// 官服受飞碟→盾牌+5：
    /// 00 000000 00000000 0B 01 0A00 01 CD C8 02 0A00 0000000000
    /// tuneId 在偏移13..14；原先私服这里写的是空占位 00 00。
    /// </summary>
    internal static void WriteFiredGainReply(OutPacket oPacket, int id, byte type, byte uni, short resultSkill, ushort tuneId)
    {
        oPacket.WriteInt(id);
        oPacket.WriteUInt();
        oPacket.WriteByte(type);
        oPacket.WriteByte(uni);
        oPacket.WriteShort(resultSkill);       // 第一处结果
        oPacket.WriteByte(0x01);
        oPacket.WriteUShort(tuneId);           // 偏移13..14：groupId*100+level
        oPacket.WriteByte(0x02);
        oPacket.WriteShort(resultSkill);       // 第二处结果
        oPacket.WriteBytes(new byte[5]);
    }
}
