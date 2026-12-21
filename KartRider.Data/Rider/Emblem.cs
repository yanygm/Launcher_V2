using ExcData;
using KartRider;
using KartRider.IO.Packet;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml;

namespace RiderData
{
    public static class Emblem
    {
        public static List<short> emblem = new List<short>();

        public static void RmOwnerEmblemPacket(SessionGroup Parent)
        {
            var owned = emblem.Union(QuestProgress.GetEmblems(Parent.UserNo).Select(id => unchecked((short)id))).ToArray();
            using (OutPacket outPacket = new OutPacket("RmOwnerEmblemPacket"))
            {
                outPacket.WriteInt(1);
                outPacket.WriteInt(1);
                outPacket.WriteInt(owned.Length);
                foreach (var item in owned)
                {
                    outPacket.WriteShort(item);
                }
                Parent.Client.Send(outPacket);
            }
        }
    }
}
