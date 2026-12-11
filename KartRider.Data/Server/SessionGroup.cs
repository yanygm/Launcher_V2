using System;
using System.Net.Sockets;

namespace KartRider
{
    public class SessionGroup
    {
        public object m_lock = new object();

        public ClientSession Client
        {
            get;
            set;
        }

        public int TimeAttackStartTicks = 0;
        internal RandomTrack.Rotation TimeAttackTrackRotation { get; } = new();
        public int SendPlaneCount = 6;
        public int TotalSendPlaneCount = 6;
        public byte PlaneCheck1 = 0;

        public static uint LucciMax = 2000000000;

        public SessionGroup(Socket clientSocket, Socket serverSocket)
        {
            this.Client = new ClientSession(this, clientSocket);
        }
    }
}
