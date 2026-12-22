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
        public uint UserNo { get; private set; }

        internal bool BindUserNo(uint userNo)
        {
            if (!Profile.PlayerIdentity.IsPersistent(userNo) || (UserNo != 0 && UserNo != userNo))
                return false;
            UserNo = userNo;
            return true;
        }

        internal uint QuestTimeAttackTrack { get; set; }
        internal TimeAttack.DuelAttempt TimeAttackDuel { get; set; }
        internal CompetitiveRanking.Attempt CompetitiveAttempt { get; set; }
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
