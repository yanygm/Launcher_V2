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
            OnlineTimeEvent.Claim(session, eventId, stepId);
            return true;
        }
    }
}
