using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using ExcData;
using KartRider.IO.Packet;
using Profile;
using RiderData;

namespace KartRider;

public class MyRoom
{
    public uint[] Players = new uint[8];
}

public class MyRoomData
{
    private static readonly Dictionary<uint, MyRoom> MyRooms = new();
    private static readonly Dictionary<uint, uint> _memberToOwner = new();
    private static readonly object _lock = new object();

    private static MyRoom GetOrCreateRoom(uint owner)
    {
        if (owner == 0)
            return null;

        lock (_lock)
        {
            if (!MyRooms.TryGetValue(owner, out var room))
            {
                room = new MyRoom();
                MyRooms[owner] = room;
            }
            return room;
        }
    }

    public static bool TryEnterMyRoom(string owner, string member) =>
        TryEnterMyRoom(PlayerIdentity.FindCurrent(owner), PlayerIdentity.FindCurrent(member));

    private static bool TryEnterMyRoom(uint owner, uint member)
    {
        if (owner == 0 || member == 0)
            return false;

        uint previousOwner = 0;
        bool added = false;

        lock (_lock)
        {
            if (_memberToOwner.TryGetValue(member, out previousOwner))
            {
                if (previousOwner == owner)
                {
                    return true;
                }

                RemoveMemberFromRoom(previousOwner, member);
            }

            var room = GetOrCreateRoom(owner);
            if (room == null)
                return false;

            if (owner == member)
            {
                for (int i = 1; i < 8; i++)
                {
                    if (room.Players[i] == member)
                        room.Players[i] = 0;
                }

                room.Players[0] = member;
                added = true;
            }
            else
            {
                for (int i = 0; i < 8; i++)
                {
                    if (room.Players[i] == member)
                        return true;
                }

                for (int i = 1; i < 8; i++)
                {
                    if (room.Players[i] == 0)
                    {
                        room.Players[i] = member;
                        _memberToOwner[member] = owner;
                        added = true;
                        break;
                    }
                }
            }

            if (!added)
                return false;

            _memberToOwner[member] = owner;
        }

        if (previousOwner != 0 && previousOwner != owner)
        {
            BroadcastRoomSlotData(previousOwner);
        }
        BroadcastRoomSlotData(owner);
        return true;
    }

    public static bool TryLeaveMyRoom(string member) => TryLeaveMyRoom(PlayerIdentity.FindCurrent(member));

    internal static bool TryLeaveMyRoom(uint member)
    {
        if (member == 0)
            return false;

        uint owner;
        bool removed;

        lock (_lock)
        {
            if (!_memberToOwner.TryGetValue(member, out owner))
                return false;

            removed = RemoveMemberFromRoom(owner, member);
            _memberToOwner.Remove(member);
        }

        if (removed)
        {
            BroadcastRoomSlotData(owner);
        }
        return removed;
    }

    private static bool RemoveMemberFromRoom(uint owner, uint member)
    {
        if (owner == 0 || member == 0)
            return false;

        if (!MyRooms.TryGetValue(owner, out var room))
            return false;

        bool removed = false;
        for (int i = 0; i < 8; i++)
        {
            if (room.Players[i] == member)
            {
                room.Players[i] = 0;
                removed = true;
                break;
            }
        }

        if (removed && IsRoomEmpty(room))
        {
            MyRooms.Remove(owner);
        }

        return removed;
    }

    private static bool IsRoomEmpty(MyRoom room)
    {
        if (room == null)
            return true;

        for (int i = 0; i < 8; i++)
        {
            if (room.Players[i] != 0)
                return false;
        }
        return true;
    }

    public static string[] GetRoomPlayers(string owner)
        => GetRoomPlayers(PlayerIdentity.FindCurrent(owner)).Select(PlayerIdentity.FindName).Where(name => name != null).ToArray();

    internal static uint[] GetRoomPlayers(uint ownerId)
    {
        if (ownerId == 0)
            return Array.Empty<uint>();

        lock (_lock)
        {
            if (!MyRooms.TryGetValue(ownerId, out var room))
                return Array.Empty<uint>();
            return room.Players.Where(userNo => userNo != 0).ToArray();
        }
    }

    private static void BroadcastRoomSlotData(uint owner)
    {
        if (owner == 0)
            return;

        MyRoom room;
        lock (_lock)
        {
            if (!MyRooms.TryGetValue(owner, out room))
                return;
        }

        if (room == null)
            return;

        var sent = new HashSet<uint>();
        for (int i = 0; i < 8; i++)
        {
            uint member = room.Players[i];
            if (member == 0 || !sent.Add(member))
                continue;

            SessionGroup session = ClientManager.GetParent(member);
            if (session != null)
            {
                RmSlotDataPacket(session, session.Client.Nickname);
            }
        }
    }

    public static void ChRpEnterMyRoomPacket(SessionGroup Parent, string Nickname, string nickname = null)
    {
        string owner = string.IsNullOrEmpty(nickname) ? Nickname : nickname;

        uint ownerId = string.IsNullOrEmpty(nickname) ? Parent.UserNo : PlayerIdentity.FindCurrent(owner);
        if (ownerId == 0)
        {
            ChRpEnterMyRoomPacket(Parent, 3);
            return;
        }

        // 玩家在 GameRoom 中直接进入 MyRoom 时，先将其移出 GameRoom。
        // 否则玩家会同时存在于 GameRoom(_playerRoomMap/房间格子) 与 MyRoom 中，
        // 导致 _playerRoomMap 残留映射，玩家无法正常离开/重新加入房间。
        int roomId = RoomManager.TryGetRoomId(Nickname);
        if (roomId != -1)
        {
            int slotId = RoomManager.GetPlayerSlotId(roomId, Nickname);
            if (slotId != -1)
            {
                RoomManager.RemovePlayer(roomId, (byte)slotId, Nickname);
            }
        }

        EnsureProfileLoaded(owner);

        if (!TryEnterMyRoom(ownerId, Parent.UserNo))
        {
            ChRpEnterMyRoomPacket(Parent, 1);
            return;
        }

        var ownerConfig = ProfileService.GetProfileConfig(owner);
        using (OutPacket outPacket = new OutPacket("ChRpEnterMyRoomPacket"))
        {
            outPacket.WriteString(owner);
            outPacket.WriteByte(0);
            outPacket.WriteShort(ownerConfig.MyRoom.MyRoom);
            outPacket.WriteByte(ownerConfig.MyRoom.MyRoomBGM);
            outPacket.WriteByte(ownerConfig.MyRoom.UseRoomPwd);
            outPacket.WriteByte(0);
            outPacket.WriteByte(ownerConfig.MyRoom.UseItemPwd);
            outPacket.WriteByte(ownerConfig.MyRoom.TalkLock);
            outPacket.WriteString(ownerConfig.MyRoom.RoomPwd);
            outPacket.WriteString("");
            outPacket.WriteString(ownerConfig.MyRoom.ItemPwd);
            outPacket.WriteShort(ownerConfig.MyRoom.MyRoomKart1);
            outPacket.WriteShort(ownerConfig.MyRoom.MyRoomKart2);
            Parent.Client.Send(outPacket);
        }
    }

    public static void ChRpEnterMyRoomPacket(SessionGroup Parent, byte errorCode = 3)
    {
        using (OutPacket outPacket = new OutPacket("ChRpEnterMyRoomPacket"))
        {
            outPacket.WriteString("");
            outPacket.WriteByte(errorCode); // 0：允许进入 3：玩家不存在 5：随机进入失败
            outPacket.WriteShort(0);
            outPacket.WriteByte(0);
            outPacket.WriteByte(0);
            outPacket.WriteByte(0);
            outPacket.WriteByte(0);
            outPacket.WriteByte(1);
            outPacket.WriteString("");//RoomPwd
            outPacket.WriteString("");
            outPacket.WriteString("");//ItemPwd 
            outPacket.WriteShort(0);
            outPacket.WriteShort(0);
            Parent.Client.Send(outPacket);
        }
        return;
    }

    public static void RmNotiMyRoomInfoPacket(SessionGroup Parent, string Nickname)
    {
        var myRoomConfig = ProfileService.GetProfileConfig(Nickname);
        using (OutPacket outPacket = new OutPacket("RmNotiMyRoomInfoPacket"))
        {
            outPacket.WriteShort(myRoomConfig.MyRoom.MyRoom);
            outPacket.WriteByte(myRoomConfig.MyRoom.MyRoomBGM);
            outPacket.WriteByte(myRoomConfig.MyRoom.UseRoomPwd);
            outPacket.WriteByte(0);
            outPacket.WriteByte(myRoomConfig.MyRoom.UseItemPwd);
            outPacket.WriteByte(myRoomConfig.MyRoom.TalkLock);
            outPacket.WriteString(myRoomConfig.MyRoom.RoomPwd);
            outPacket.WriteString("");
            outPacket.WriteString(myRoomConfig.MyRoom.ItemPwd);
            outPacket.WriteShort(myRoomConfig.MyRoom.MyRoomKart1);
            outPacket.WriteShort(myRoomConfig.MyRoom.MyRoomKart2);
            Parent.Client.Send(outPacket);
        }
    }

    public static void RmRiderTalkPacket(string Nickname, string Message)
    {
        uint userNo = PlayerIdentity.FindCurrent(Nickname);
        uint owner = GetRoomOwner(userNo);
        if (owner == 0)
            return;

        MyRoom room;
        lock (_lock)
        {
            if (!MyRooms.TryGetValue(owner, out room))
                return;
        }

        if (room == null)
            return;

        int slotIndex = -1;
        for (int i = 0; i < 8; i++)
        {
            if (room.Players[i] == userNo)
            {
                slotIndex = i;
                break;
            }
        }

        if (slotIndex < 0)
            return;

        using (OutPacket outPacket = new OutPacket("RmRiderEchoPacket"))
        {
            outPacket.WriteInt(slotIndex);
            outPacket.WriteString(Message);
            var sent = new HashSet<uint>();
            for (int i = 0; i < 8; i++)
            {
                uint member = room.Players[i];
                if (member == 0 || member == userNo)
                    continue;

                if (!sent.Add(member))
                    continue;

                SessionGroup session = ClientManager.GetParent(member);
                if (session != null)
                {
                    session.Client.Send(outPacket);
                }
            }
        }
    }

    public static string GetRoomOwnerByNickname(string nickname) =>
        PlayerIdentity.FindName(GetRoomOwner(PlayerIdentity.FindCurrent(nickname)));

    internal static uint GetRoomOwner(uint userNo)
    {
        if (userNo == 0) return 0;

        lock (_lock)
        {
            if (MyRooms.ContainsKey(userNo)) return userNo;
            return _memberToOwner.GetValueOrDefault(userNo);
        }
    }

    private static void EnsureProfileLoaded(string nickname)
    {
        if (string.IsNullOrEmpty(nickname))
            return;

        if (!Profile.FileName.FileNames.ContainsKey(nickname))
        {
            Profile.FileName.Load(nickname);
        }
    }

    private static IPEndPoint GetPlayerEndPoint(string nickname)
    {
        if (string.IsNullOrEmpty(nickname))
            return new IPEndPoint(System.Net.IPAddress.Any, 0);

        EnsureProfileLoaded(nickname);
        var profile = ProfileService.GetProfileConfig(nickname);
        try
        {
            IPEndPoint client = ClientManager.ClientToIPEndPoint(profile.Rider.ClientId);
            if (client != null)
            {
                return new IPEndPoint(client.Address, profile.Rider.P2pPort);
            }
        }
        catch
        {
        }

        return new IPEndPoint(System.Net.IPAddress.Any, 0);
    }

    private static void WriteEmptySlot(OutPacket outPacket)
    {
        outPacket.WriteBytes(new byte[132]);
        outPacket.WriteByte(0xFF);
    }

    private static void WritePlayerSlot(OutPacket outPacket, uint userNo)
    {
        string nickname = PlayerIdentity.FindName(userNo);
        if (string.IsNullOrEmpty(nickname))
        {
            WriteEmptySlot(outPacket);
            return;
        }

        EnsureProfileLoaded(nickname);
        var profile = ProfileService.GetProfileConfig(nickname);

        outPacket.WriteUInt(userNo);
        outPacket.WriteEndPoint(GetPlayerEndPoint(nickname));
        outPacket.WriteEndPoint(new IPEndPoint(IPAddress.Any, 0));
        outPacket.WriteString(nickname);
        GameSupport.GetRider(nickname, outPacket);
        outPacket.WriteUInt(profile.Rider.RP);
        outPacket.WriteBytes(new byte[29]);
        ClubInfo club = ClubStore.GetByNickname(nickname);
        outPacket.WriteString(club == null ? "" : club.Name);
        outPacket.WriteByte(0);
    }

    public static void RmSlotDataPacket(SessionGroup Parent, string Nickname)
    {
        using (OutPacket outPacket = new OutPacket("RmSlotDataPacket"))
        {
            uint owner = GetRoomOwner(Parent.UserNo);
            MyRoom room = null;
            lock (_lock)
            {
                if (MyRooms.TryGetValue(owner, out var foundRoom))
                {
                    room = foundRoom;
                }
            }

            if (room != null)
            {
                for (int i = 0; i < 8; i++)
                {
                    WritePlayerSlot(outPacket, room.Players[i]);
                }
            }
            else
            {
                for (int i = 0; i < 8; i++)
                {
                    WriteEmptySlot(outPacket);
                }
            }

            Parent.Client.Send(outPacket);
        }
    }

    public static void ChRpSecedeMyRoomPacket(SessionGroup Parent, string Nickname)
    {
        TryLeaveMyRoom(Parent.UserNo);
        using (OutPacket outPacket = new OutPacket("ChRpSecedeMyRoomPacket"))
        {
            outPacket.WriteByte(1);
            Parent.Client.Send(outPacket);
        }
    }

    public static void RmRequestItemsPacket(SessionGroup Parent, string Nickname)
    {
        string MasterNickname = GetRoomOwnerByNickname(Nickname);
        if (string.IsNullOrEmpty(MasterNickname))
        {
            using (OutPacket outPacket = new OutPacket("RmOwnerItemEnchantPacket"))
            {
                outPacket.WriteInt(0);
                Parent.Client.Send(outPacket);
            }
        }
        else
        {
            if (!FileName.FileNames.ContainsKey(MasterNickname))
            {
                FileName.Load(MasterNickname);
            }
            var filename = FileName.FileNames[MasterNickname];

            RmOwnerItemEnchantPacket(Parent, filename);
            RmOwnerItemPacket(Parent, filename);
        }
    }

    public static void RmOwnerItemEnchantPacket(SessionGroup Parent, fileName filename)
    {
        var TuneList = new List<Tune>();
        if (File.Exists(filename.TuneData_LoadFile))
        {
            TuneList = JsonHelper.DeserializeNoBom<List<Tune>>(filename.TuneData_LoadFile) ?? new List<Tune>();
        }

        int range = 26;//分批次数
        int times = TuneList.Count / range + (TuneList.Count % range > 0 ? 1 : 0);
        for (int i = 0; i < times; i++)
        {
            var tempList = TuneList.GetRange(i * range, (i + 1) * range > TuneList.Count ? (TuneList.Count - i * range) : range);
            int TuneCount = tempList.Count;
            using (OutPacket oPacket = new OutPacket("RmOwnerItemEnchantPacket"))
            {
                oPacket.WriteInt(TuneCount);
                for (var f = 0; f < TuneCount; f++)
                {
                    oPacket.WriteShort(3);
                    oPacket.WriteShort(tempList[f].ID);
                    oPacket.WriteShort(tempList[f].SN);
                    oPacket.WriteShort(0);
                    oPacket.WriteShort(0);
                    oPacket.WriteShort(tempList[f].Tune1);
                    oPacket.WriteShort(tempList[f].Tune2);
                    oPacket.WriteShort(tempList[f].Tune3);
                    oPacket.WriteShort(tempList[f].Slot1);
                    oPacket.WriteShort(tempList[f].Count1);
                    oPacket.WriteShort(tempList[f].Slot2);
                    oPacket.WriteShort(tempList[f].Count2);
                }
                Parent.Client.Send(oPacket);
            }
        }
    }

    public static void RmOwnerItemPacket(SessionGroup Parent, fileName filename)
    {
        int range = 26;//分批次数
        int count = 1;

        var newkart = new List<NewKart>();
        if (File.Exists(filename.NewKart_LoadFile))
        {
            newkart = JsonHelper.DeserializeNoBom<List<NewKart>>(filename.NewKart_LoadFile) ?? new List<NewKart>();
        }

        var newitem = Stock.LoadNewItem(filename);
        foreach (var kart in newkart)
        {
            newitem.Add(new NewItem
            {
                itemCatId = 3,
                itemId = kart.KartID,
                itemSn = kart.KartSN,
                itemCount = 1,
                endTime = DateTime.MinValue
            });
        }

        int newitemTimes = newitem.Count / range + (newitem.Count % range > 0 ? 1 : 0);

        var PartsList = new List<Parts>();
        if (File.Exists(filename.PartsData_LoadFile))
        {
            PartsList = JsonHelper.DeserializeNoBom<List<Parts>>(filename.PartsData_LoadFile) ?? new List<Parts>();
        }
        int PartsListTimes = PartsList.Count / range + (PartsList.Count % range > 0 ? 1 : 0);

        var Parts12List = new List<Parts12>();
        if (File.Exists(filename.Parts12Data_LoadFile))
        {
            Parts12List = JsonHelper.DeserializeNoBom<List<Parts12>>(filename.Parts12Data_LoadFile) ?? new List<Parts12>();
        }
        int Parts12ListTimes = Parts12List.Count / range + (Parts12List.Count % range > 0 ? 1 : 0);

        int AllCount = newitemTimes + PartsListTimes + Parts12ListTimes;

        if (newitem.Count == 0)
        {
            using (OutPacket oPacket = new OutPacket("RmOwnerItemPacket"))
            {
                oPacket.WriteInt(1);
                oPacket.WriteInt(1);
                oPacket.WriteInt(0);
                oPacket.WriteBytes(new byte[16]);
                oPacket.WriteInt(1);
                oPacket.WriteInt(1);
                Parent.Client.Send(oPacket);
            }
            return;
        }

        for (int i = 0; i < newitemTimes; i++)
        {
            var tempList = newitem.GetRange(i * range, (i + 1) * range > newitem.Count ? (newitem.Count - i * range) : range);
            using (OutPacket oPacket = new OutPacket("RmOwnerItemPacket"))
            {
                oPacket.WriteInt(newitemTimes);
                oPacket.WriteInt(i + 1);
                oPacket.WriteInt(tempList.Count);
                foreach (var item in tempList)
                {
                    oPacket.WriteUShort(item.itemCatId);
                    oPacket.WriteUShort(item.itemId);
                    oPacket.WriteUShort(item.itemSn);
                    oPacket.WriteUShort(item.itemCount);
                    oPacket.WriteByte(0); // 禁止道具开关已移除，恒 0
                    oPacket.WriteByte(0);
                    oPacket.WriteTime(item.endTime);
                    oPacket.WriteByte(0);
                    oPacket.WriteByte(0);
                    oPacket.WriteShort(0);
                }
                oPacket.WriteBytes(new byte[16]);
                oPacket.WriteInt(AllCount);
                oPacket.WriteInt(count++);
                Parent.Client.Send(oPacket);
            }
        }

        for (int i = 0; i < PartsListTimes; i++)
        {
            var tempList = PartsList.GetRange(i * range, (i + 1) * range > PartsList.Count ? (PartsList.Count - i * range) : range);
            int parts = tempList.Count;
            using (OutPacket oPacket = new OutPacket("RmOwnerItemPacket"))
            {
                oPacket.WriteInt(PartsListTimes);
                oPacket.WriteInt(i + 1);
                oPacket.WriteInt(0);
                oPacket.WriteInt(0);
                oPacket.WriteInt(parts);
                for (var f = 0; f < parts; f++)
                {
                    oPacket.WriteShort(tempList[f].ID);
                    oPacket.WriteShort(tempList[f].SN);
                    oPacket.WriteShort(0);
                    oPacket.WriteShort(-1);
                    oPacket.WriteShort(0);
                    oPacket.WriteShort(tempList[f].Engine);
                    oPacket.WriteByte(tempList[f].EngineGrade);
                    oPacket.WriteShort(tempList[f].EngineValue);
                    oPacket.WriteShort(tempList[f].Handle);
                    oPacket.WriteByte(tempList[f].HandleGrade);
                    oPacket.WriteShort(tempList[f].HandleValue);
                    oPacket.WriteShort(tempList[f].Wheel);
                    oPacket.WriteByte(tempList[f].WheelGrade);
                    oPacket.WriteShort(tempList[f].WheelValue);
                    oPacket.WriteShort(tempList[f].Booster);
                    oPacket.WriteByte(tempList[f].BoosterGrade);
                    oPacket.WriteShort(tempList[f].BoosterValue);
                    V1CosmeticParts.WriteSlot(oPacket, 68, tempList[f].Coating);
                    V1CosmeticParts.WriteSlot(oPacket, 69, tempList[f].TailLamp);
                }
                oPacket.WriteBytes(new byte[8]);
                oPacket.WriteInt(AllCount);
                oPacket.WriteInt(count++);
                Parent.Client.Send(oPacket);
            }
        }

        for (int i = 0; i < Parts12ListTimes; i++)
        {
            var tempList = Parts12List.GetRange(i * range, (i + 1) * range > Parts12List.Count ? (Parts12List.Count - i * range) : range);
            int parts12 = tempList.Count;
            using (OutPacket oPacket = new OutPacket("RmOwnerItemPacket"))
            {
                oPacket.WriteInt(Parts12ListTimes);
                oPacket.WriteInt(i + 1);
                oPacket.WriteInt(0);
                oPacket.WriteInt(0);
                oPacket.WriteInt(0);
                oPacket.WriteInt(parts12);
                for (var f = 0; f < parts12; f++)
                {
                    oPacket.WriteShort(tempList[f].ID);
                    oPacket.WriteShort(tempList[f].SN);
                    oPacket.WriteShort(0);
                    oPacket.WriteShort(-1);
                    oPacket.WriteShort(0);
                    oPacket.WriteShort(tempList[f].Engine);
                    oPacket.WriteShort(1);
                    oPacket.WriteShort(tempList[f].Handle);
                    oPacket.WriteShort(1);
                    oPacket.WriteShort(tempList[f].Wheel);
                    oPacket.WriteShort(1);
                    oPacket.WriteShort(tempList[f].Booster);
                    oPacket.WriteShort(1);
                    oPacket.WriteShort(tempList[f].Coating);
                    oPacket.WriteShort(0);
                    oPacket.WriteShort(tempList[f].TailLamp);
                    oPacket.WriteShort(0);
                    oPacket.WriteShort(tempList[f].BoosterEffect);
                    oPacket.WriteShort(0);
                    oPacket.WriteShort(0);
                    oPacket.WriteShort(0);
                    oPacket.WriteShort(0);
                    oPacket.WriteShort(0);
                    oPacket.WriteShort(0);
                    oPacket.WriteShort(0);
                    oPacket.WriteShort(0);
                    oPacket.WriteShort(0);
                    oPacket.WriteShort(tempList[f].ExceedType);
                    oPacket.WriteShort(0);
                }
                oPacket.WriteBytes(new byte[4]);
                oPacket.WriteInt(AllCount);
                oPacket.WriteInt(count++);
                Parent.Client.Send(oPacket);
            }
        }
    }
}
