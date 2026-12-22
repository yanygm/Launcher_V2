using KartRider.IO.Packet;
using KartRider_PacketName;

namespace KartRider.Packet
{
    internal sealed class PqAddTimeEventTimerPacket : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqAddTimeEventTimerPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            OnlineTimeEvent.Tick(session, requested: true);
            return true;
        }
    }

    internal sealed class PqAddTimeEventCheckStepPacket : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqAddTimeEventCheckStepPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            OnlineTimeEvent.CheckStep(session);
            return true;
        }
    }

    internal sealed class PqAddTimeEventReqRewardPacket : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqAddTimeEventReqRewardPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            int first = inPacket.Available >= 4 ? inPacket.ReadInt() : -1;
            int eventId = 0;
            int stepId = first;
            if (inPacket.Available >= 4)
            {
                eventId = first;
                stepId = inPacket.ReadInt();
            }
            // 当前客户端还附带自己的活动时间；是否开放和达标由服务端时间及存档判定。
            OnlineTimeEvent.Claim(session, eventId, stepId);
            return true;
        }
    }
}
