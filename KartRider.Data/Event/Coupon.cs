using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using KartRider.IO.Packet;
using Profile;
using KartRider.Logging;

namespace KartRider;

public class Coupon
{
    public string CouponNO { get; set; } // L25
    public uint stockId { get; set; }
    public int Count { get; set; }
}

public class Gift
{
    public uint stockId { get; set; }
    public DateTime Sent { get; set; }
    public DateTime Receive { get; set; }
    public string Message { get; set; }
    public int ID { get; set; }
    public string Giver { get; set; }
    public uint GiverUserNo { get; set; }
    public bool Received { get; set; } = false;
}

public class RewardBox
{
    public long ID { get; set; }
    public byte Type { get; set; }
    public uint stockId { get; set; }
}

public static class CouponList
{
    private static readonly object CouponLock = new object(); // 兑换码文件读写锁，避免并发兑换导致重复兑换

    public static void QueryCoupon(SessionGroup Parent, string Coupon, bool Use = false)
    {
        lock (CouponLock)
        {
            QueryCouponInternal(Parent, Coupon, Use);
        }
    }

    private static void QueryCouponInternal(SessionGroup Parent, string Coupon, bool Use = false)
    {
        var CouponList = new List<Coupon>();
        if (File.Exists(FileName.Coupon))
        {
            try
            {
                CouponList = JsonHelper.DeserializeNoBom<List<Coupon>>(FileName.Coupon) ?? new List<Coupon>();
            }
            catch
            {
                CouponList = new List<Coupon>();
            }
        }
        string couponKey = (Coupon ?? string.Empty).Trim();
        string CouponNormalize(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var sb = new System.Text.StringBuilder(s.Length);
            foreach (char ch in s)
            {
                if (char.IsLetterOrDigit(ch)) sb.Append(char.ToUpperInvariant(ch));
            }
            return sb.ToString();
        }
        string couponNorm = CouponNormalize(couponKey);
        Coupon value = CouponList.FirstOrDefault(x =>
            string.Equals((x.CouponNO ?? string.Empty).Trim(), couponKey, StringComparison.OrdinalIgnoreCase));
        if (value == null && couponNorm.Length > 0)
        {
            value = CouponList.FirstOrDefault(x => CouponNormalize(x.CouponNO) == couponNorm);
        }
        Log.Debug($"[Coupon] 查询兑换码 \"{couponKey}\"（长度 {couponKey.Length}，归一化 \"{couponNorm}\"）（{(Use ? "使用" : "校验")}）：文件 {FileName.Coupon} 存在={File.Exists(FileName.Coupon)}，列表 {CouponList.Count} 条，命中={value != null}");
        if (value == null && CouponList.Count > 0)
        {
            Log.Debug($"[Coupon] 文件里的兑换码：{string.Join(" | ", CouponList.Select(x => $"\"{x.CouponNO}\"(len={x.CouponNO?.Length ?? 0})"))}");
        }
        string replyName = Use ? "SpRpUseCoupon" : "SpRpQueryCoupon";
        if (value == null)
        {
            using (OutPacket outPacket = new OutPacket(replyName))
            {
                outPacket.WriteInt(17); // 17-错误;19-已使用
                outPacket.WriteByte(0);
                outPacket.WriteInt(0);
                outPacket.WriteInt(0);
                outPacket.WriteByte(0);
                Parent.Client.Send(outPacket);
            }
        }
        else
        {
            if (Use)
            {
                // 扣减优惠券数量并发送成功响应
                using (OutPacket outPacket = new OutPacket("SpRpUseCoupon"))
                {
                    outPacket.WriteInt(0);
                    Parent.Client.Send(outPacket);
                }
                value.Count--;
                File.WriteAllText(FileName.Coupon, JsonHelper.Serialize(CouponList));
                Log.Info($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] 玩家 {Parent.Client.Nickname} 兑换了兑换码 {value.CouponNO}(stockId: {value.stockId})，剩余数量: {value.Count}");
                Stock.GetStockItem(Parent, value.stockId);
                return;
            }

            using (OutPacket outPacket = new OutPacket("SpRpQueryCoupon"))
            {
                outPacket.WriteInt(0); // 成功
                outPacket.WriteByte(0);
                outPacket.WriteUInt(value.stockId);
                outPacket.WriteInt(0);
                outPacket.WriteByte(0);
                Parent.Client.Send(outPacket);
            }
        }
    }

    public static void DuplicatedItem(SessionGroup Parent, uint stockId)
    {
        var PayBool = false;
        if (Stock.PriceList.ContainsKey(stockId))
        {
            var priceConfig = ProfileService.GetProfileConfig(Parent.Client.Nickname);
            PayBool = Stock.Pay(Parent.Client.Nickname, stockId, priceConfig);
        }

        if (PayBool)
        {
            using (OutPacket outPacket = new OutPacket("SpRpDuplicatedItemPacket"))
            {
                outPacket.WriteInt(0); // 0-验证成功;1-验证失败
                outPacket.WriteUShort(0); // itemCatId
                outPacket.WriteUShort(0); // itemId
                outPacket.WriteByte(0);
                outPacket.WriteUShort(0); // itemCount
                Parent.Client.Send(outPacket);
            }
        }
        else
        {
            using (OutPacket outPacket = new OutPacket("SpRpDuplicatedItemPacket"))
            {
                outPacket.WriteInt(1); // 0-验证成功;1-验证失败
                outPacket.WriteUShort(0); // itemCatId
                outPacket.WriteUShort(0); // itemId
                outPacket.WriteByte(0);
                outPacket.WriteUShort(0); // itemCount
                Parent.Client.Send(outPacket);
            }
        }
    }

    public static void GiveGift(SessionGroup Parent, string UserName, uint stockId, string Message, string Password)
    {
        uint recipient = PlayerIdentity.FindCurrent(UserName);
        bool sent = false;
        lock (QuestProgress.ProgressLock)
        {
            var files = FileName.Load(recipient);
            if (Parent.UserNo != 0 && files != null && Stock.TryGet(stockId, out var items) && items.Count > 0)
            {
                var gifts = LoadGifts(files);
                if (gifts != null)
                {
                    gifts.Add(new Gift
                    {
                        ID = gifts.Select(gift => gift.ID).DefaultIfEmpty().Max() + 1,
                        stockId = stockId,
                        Sent = DateTime.Now,
                        Receive = DateTime.Now,
                        Message = Message,
                        Giver = Parent.Client.Nickname,
                        GiverUserNo = Parent.UserNo
                    });
                    JsonHelper.WriteAllTextAtomic(files.GiveGift_LoadFile, JsonHelper.Serialize(gifts), allowCopyFallback: false);
                    sent = true;
                }
            }
        }
        using (OutPacket outPacket = new OutPacket("PrCnChkPassword"))
        {
            outPacket.WriteByte(sent ? (byte)1 : (byte)0);
            Parent.Client.Send(outPacket);
        }
    }

    private static List<Gift> LoadGifts(fileName files) => files == null ? null :
        File.Exists(files.GiveGift_LoadFile) ? JsonHelper.DeserializeNoBom<List<Gift>>(files.GiveGift_LoadFile) : new List<Gift>();

    public static void GetGiftList(SessionGroup Parent, bool Received = false)
    {
        List<Gift> GiftList;
        lock (QuestProgress.ProgressLock)
            GiftList = LoadGifts(FileName.Load(Parent.UserNo)) ?? new List<Gift>();

        if (Received == false)
        {
            var SentList = GiftList.Where(g => !g.Received).ToList();

            if (SentList.Count <= 0)
            {
                using (OutPacket outPacket = new OutPacket("SpRpGetGiftListIncomingPacket"))
                {
                    outPacket.WriteInt(1);
                    outPacket.WriteInt(1);
                    outPacket.WriteInt(0);
                    Parent.Client.Send(outPacket);
                }
                return;
            }

            int range = 10;//分批次数
            int times = SentList.Count / range + (SentList.Count % range > 0 ? 1 : 0);
            for (int i = 0; i < times; i++)
            {
                var tempList = SentList.GetRange(i * range, (i + 1) * range > SentList.Count ? (SentList.Count - i * range) : range);
                using (OutPacket outPacket = new OutPacket("SpRpGetGiftListIncomingPacket"))
                {
                    outPacket.WriteInt(times);
                    outPacket.WriteInt(i + 1);
                    outPacket.WriteInt(tempList.Count);
                    foreach (var Gift in tempList)
                    {
                        outPacket.WriteUInt(Gift.stockId);
                        outPacket.WriteDateTime(Gift.Sent);
                        outPacket.WriteDateTime(Gift.Receive);
                        outPacket.WriteString(Gift.Message);
                        outPacket.WriteInt(Gift.ID);
                        outPacket.WriteString(PlayerIdentity.FindName(Gift.GiverUserNo) ?? Gift.Giver);
                        outPacket.WriteBool(Gift.Received);
                        outPacket.WriteHexString("FF FF FF 7F");
                    }
                    Parent.Client.Send(outPacket);
                }
            }
        }
        else
        {
            var ReceiveList = GiftList.Where(g => g.Received).Reverse().Take(10).ToList();

            using (OutPacket outPacket = new OutPacket("SpRpGetGiftListReceivedPacket"))
            {
                outPacket.WriteInt(ReceiveList.Count);
                foreach (var Gift in ReceiveList)
                {
                    outPacket.WriteUInt(Gift.stockId);
                    outPacket.WriteDateTime(Gift.Sent);
                    outPacket.WriteDateTime(Gift.Receive);
                    outPacket.WriteString(Gift.Message);
                    outPacket.WriteInt(Gift.ID);
                    outPacket.WriteString(PlayerIdentity.FindName(Gift.GiverUserNo) ?? Gift.Giver);
                    outPacket.WriteBool(Gift.Received);
                    outPacket.WriteHexString("FF FF FF 7F");
                }
                Parent.Client.Send(outPacket);
            }
        }
    }

    public static void ReceiveGift(SessionGroup Parent, int giftId)
    {
        bool received = false;
        lock (QuestProgress.ProgressLock)
        {
            var files = FileName.Load(Parent.UserNo);
            var gifts = LoadGifts(files);
            var gift = gifts?.FirstOrDefault(candidate => candidate.ID == giftId && !candidate.Received);
            if (gift != null && Stock.TryGet(gift.stockId, out _))
            {
                gift.Received = true;
                gift.Receive = DateTime.Now;
                JsonHelper.WriteAllTextAtomic(files.GiveGift_LoadFile, JsonHelper.Serialize(gifts), allowCopyFallback: false);
                Stock.GetStockItem(Parent, gift.stockId);
                received = true;
            }
        }
        using var packet = new OutPacket("SpRepReceiveGiftPacket");
        packet.WriteInt(received ? 0 : 1);
        Parent.Client.Send(packet);
    }

    public static void Delete(SessionGroup Parent, int giftId, bool Receive = false)
    {
        string packetName = Receive ? "SpRepDeleteReceiveLogPacket" : "SpRepDeleteGiftPacket";
        bool removed = false;
        lock (QuestProgress.ProgressLock)
        {
            var files = FileName.Load(Parent.UserNo);
            var gifts = LoadGifts(files);
            var gift = gifts?.FirstOrDefault(candidate => candidate.ID == giftId);
            if (gift != null)
            {
                gifts.Remove(gift);
                JsonHelper.WriteAllTextAtomic(files.GiveGift_LoadFile, JsonHelper.Serialize(gifts), allowCopyFallback: false);
                removed = true;
            }
        }
        using var packet = new OutPacket(packetName);
        packet.WriteInt(removed ? 0 : 1);
        Parent.Client.Send(packet);
    }

    public static void GetRewardBox(SessionGroup Parent)
    {
        var filename = FileName.Load(Parent.UserNo);
        var RewardBoxList = new List<RewardBox>();
        if (filename != null && File.Exists(filename.RewardBox_LoadFile))
        {
            try
            {
                RewardBoxList = JsonHelper.DeserializeNoBom<List<RewardBox>>(filename.RewardBox_LoadFile) ?? new List<RewardBox>();
            }
            catch
            {
                RewardBoxList = new List<RewardBox>();
            }
        }

        RewardBoxList.AddRange(QuestProgress.GetStockRewards(Parent.UserNo));
        if (RewardBoxList.Count <= 0)
        {
            using (OutPacket outPacket = new OutPacket("SpRpEnterRewardBoxStage"))
            {
                outPacket.WriteInt(0);
                outPacket.WriteInt(0);
                outPacket.WriteByte(1);
                Parent.Client.Send(outPacket);
            }
            return;
        }

        int range = 8;//分批次数
        int times = RewardBoxList.Count / range + (RewardBoxList.Count % range > 0 ? 1 : 0);
        for (int i = 0; i < times; i++)
        {
            var tempList = RewardBoxList.GetRange(i * range, (i + 1) * range > RewardBoxList.Count ? (RewardBoxList.Count - i * range) : range);
            using (OutPacket outPacket = new OutPacket("SpRpEnterRewardBoxStage"))
            {
                outPacket.WriteInt(tempList.Count);
                foreach (var RewardBox in tempList)
                {
                    outPacket.WriteLong(RewardBox.ID);
                    outPacket.WriteByte(RewardBox.Type);
                    outPacket.WriteUInt(RewardBox.stockId);
                    outPacket.WriteDateTime(DateTime.Now);
                    outPacket.WriteDateTime(DateTime.Now.AddDays(7));
                }
                outPacket.WriteInt(RewardBoxList.Count);
                outPacket.WriteByte((byte)(i + 1));
                Parent.Client.Send(outPacket);
            }
        }
    }

    public static void ReceiveReward(SessionGroup Parent, long RewardBoxId, uint stockId)
    {
        bool? questClaim = QuestProgress.ClaimStockReward(Parent, RewardBoxId, stockId);
        if (questClaim.HasValue)
        {
            using var reply = new OutPacket("SpRpReceiveRewardItemPacket");
            reply.WriteInt(questClaim.Value ? 0 : 1);
            Parent.Client.Send(reply);
            return;
        }
        lock (QuestProgress.ProgressLock)
            ReceiveLegacyReward(Parent, RewardBoxId, stockId);
    }

    private static void ReceiveLegacyReward(SessionGroup Parent, long RewardBoxId, uint stockId)
    {
        var filename = FileName.Load(Parent.UserNo);
        var RewardBoxList = new List<RewardBox>();
        if (filename != null && File.Exists(filename.RewardBox_LoadFile))
        {
            try
            {
                RewardBoxList = JsonHelper.DeserializeNoBom<List<RewardBox>>(filename.RewardBox_LoadFile) ?? new List<RewardBox>();
            }
            catch
            {
                RewardBoxList = new List<RewardBox>();
            }
        }
        var RewardBox = RewardBoxList.FirstOrDefault(r => r.ID == RewardBoxId && r.stockId == stockId);
        if (RewardBox != null)
        {
            using (OutPacket outPacket = new OutPacket("SpRpReceiveRewardItemPacket"))
            {
                outPacket.WriteInt(0);
                Parent.Client.Send(outPacket);
            }
            RewardBoxList.Remove(RewardBox);
            JsonHelper.WriteAllTextAtomic(filename.RewardBox_LoadFile, JsonHelper.Serialize(RewardBoxList), allowCopyFallback: false);
            Stock.GetStockItem(Parent, stockId);
        }
        else
        {
            using (OutPacket outPacket = new OutPacket("SpRpReceiveRewardItemPacket"))
            {
                outPacket.WriteInt(1);
                Parent.Client.Send(outPacket);
            }
        }
    }
}
