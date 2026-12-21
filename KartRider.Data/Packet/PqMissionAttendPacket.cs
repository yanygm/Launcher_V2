using KartRider.IO.Packet;
using KartRider_PacketName;
using System;

namespace KartRider.Packet
{
    internal sealed class PqMissionAttendPacket : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqMissionAttendPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            int action = inPacket.Available >= 4 ? inPacket.ReadInt() : 0;
            int requested = inPacket.Available >= 4 ? inPacket.ReadInt() : 0;
            using var packet = new OutPacket("PrMissionAttendPacket");
            MissionAttendance.WriteDetail(session.UserNo, action, requested, packet, DateTime.Now);
            session.Client.Send(packet);
            return true;
        }
    }
}
