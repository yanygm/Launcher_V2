using ExcData;
using KartRider;
using KartRider.Common.Network;
using KartRider.Common.Utilities;
using KartRider.IO.Packet;
using KartRider.Logging;
using KartRider_PacketName;
using Profile;
using RiderData;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Windows.Forms.Design;
using System.Xml;
using System.Xml.Linq;

namespace KartRider.Packet
{
    /// <summary>处理 <see cref="PacketName.SpRqRenameRidPacket"/> 数据包。</summary>
    internal sealed class SpRqRenameRidPacket : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.SpRqRenameRidPacket;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            var oldNickname = session.Client.Nickname;
            var newNickname = inPacket.ReadString(false);

            if (!ClientSession.IsSafeNickname(newNickname))
            {
                // 拒绝含路径分隔符/穿越字符的昵称（原实现直接拼路径做 Directory.Move，可越出安装目录）
                Log.Warn($"[Rename] 非法昵称: {newNickname}");
                using (OutPacket outPacket = new OutPacket("SpRpRenameRidPacket"))
                {
                    outPacket.WriteInt(1);
                    session.Client.Send(outPacket);
                }
                return true;
            }

            if (!FileName.FileNames.ContainsKey(oldNickname))
            {
                // 旧昵称未加载，拒绝改名
                using (OutPacket outPacket = new OutPacket("SpRpRenameRidPacket"))
                {
                    outPacket.WriteInt(1);
                    session.Client.Send(outPacket);
                }
                return true;
            }
            var filename = FileName.FileNames[oldNickname];
            string newfile = Path.GetFullPath(Path.Combine(FileName.ProfileDir, newNickname));
            if (!ClientSession.IsUnderProfileDir(newfile))
            {
                Log.Warn($"[Rename] 目标路径越界: {newfile}");
                using (OutPacket outPacket = new OutPacket("SpRpRenameRidPacket"))
                {
                    outPacket.WriteInt(1);
                    session.Client.Send(outPacket);
                }
                return true;
            }

            uint userNo;
            lock (ClubStore.Gate)
            {
                if (!Directory.Exists(filename.NicknameDir) || Directory.Exists(newfile))
                {
                    SendResult(session, 1);
                    return true;
                }

                try
                {
                    userNo = session.UserNo;
                    if (userNo == 0)
                    {
                        SendResult(session, 1);
                        return true;
                    }
                    if (!ClubStore.PreparePlayerRename(userNo, oldNickname))
                    {
                        SendResult(session, 1);
                        return true;
                    }
                    TrackRankData.PreparePlayerRename(userNo, oldNickname);
                    AdminWeb.PreparePlayerRename(userNo, oldNickname);
                    ClientManager.MovePlayerProfile(userNo, oldNickname, newNickname, filename.NicknameDir, newfile);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warn($"[Rename] 无法将 {oldNickname} 改为 {newNickname}：{ex.Message}");
                    SendResult(session, 1);
                    return true;
                }

                session.Client.Nickname = newNickname;
                ClubStore.OnPlayerRenamed(userNo, oldNickname, newNickname);
            }

            AdminHistory.OnPlayerRenamed(userNo, oldNickname, newNickname);
            RoomManager.OnNicknameChanged(oldNickname, newNickname);
            if (ProfileService.SettingConfig.Name == oldNickname)
            {
                ProfileService.SettingConfig.Name = newNickname;
                ProfileService.SaveSettings();
            }
            SendResult(session, 0);
            return true;
        }

        private static void SendResult(SessionGroup session, int result)
        {
            using var packet = new OutPacket("SpRpRenameRidPacket");
            packet.WriteInt(result);
            session.Client.Send(packet);
        }
    }
}
