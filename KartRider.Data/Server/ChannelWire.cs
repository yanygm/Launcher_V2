using System;

namespace KartRider;

internal readonly record struct ChannelWire(ushort Channel, ushort Extra)
{
    internal static ChannelWire FromSwitch(byte raw, ushort extra) => new(unchecked((byte)(raw - 1)), extra);
    internal static ChannelWire FromMoveIn(uint value) => new((ushort)(value & 0xffff), (ushort)(value >> 16));

    // 保留普通切换只返回频道的兼容路径；非零附加值必须与原回复完全一致。
    internal bool Matches(ChannelWire incoming) => incoming == this ||
        (incoming.Extra == 0 && Channel == incoming.Channel);
}
