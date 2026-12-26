using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ExcData;
using KartRider.IO.Packet;
using KartRider.Logging;
using Profile;
using RiderData;

namespace KartRider
{
    public static class Stock
    {
        // key为stockId，value为该stock下的item列表
        public static Dictionary<uint, List<item>> StockList = new Dictionary<uint, List<item>>();

        /// <summary>stockId → 商品中文名（来自 zeta_/cn/shop/data/stock.kml 的 stockName 属性）。</summary>
        public static Dictionary<uint, string> StockName = new Dictionary<uint, string>();
        public static Dictionary<uint, price> PriceList = new Dictionary<uint, price>();
        public static Dictionary<ushort, uint> LucciList = new Dictionary<ushort, uint>
        {
            { 1, 100 },
            { 2, 500 },
            { 3, 1000 },
            { 4, 5000 },
            { 5, 10000 },
            { 7, 100000 },
            { 9, 200 },
            { 10, 300 },
            { 13, 1000 },
            { 14, 2000 },
            { 15, 3000 },
            { 16, 5000 },
            { 17, 10000 },
            { 18, 20000 },
            { 19, 30000 },
            { 20, 50000 },
            { 21, 100000 },
            { 22, 500000 },
            { 23, 1000000 },
            { 24, 5000000 }
        };

        /**
         * 尝试获取指定stockId的item列表
         * @param stockId 商品Id
         * @param itemList 输出的item列表
         */
        public static bool TryGet(uint stockId, out List<item> itemList)
        {
            return StockList.TryGetValue(stockId, out itemList);
        }

        public static void GetStockItem(SessionGroup Parent, uint stockId)
        {
            TryGet(stockId, out List<item> itemList);
            Log.Info($"{itemList.Count}");
            foreach (item Item in itemList)
            {
                if (ItemBlacklist.IsBlocked(Item.itemCatId, Item.itemId))
                {
                    Log.Info($"[ItemBlacklist] 拒绝发放 cat={Item.itemCatId} id={Item.itemId}");
                    continue;
                }
                if (Item.itemCatId == 3 && Item.expireDay == 0)
                {
                    AddNewKart(Parent, Item.itemId);
                }
                else
                {
                    AddNewItem(Parent.Client.Nickname, Item);
                }
            }
        }

        public static void ShopBuy(SessionGroup Parent, uint stockId, byte priceType)
        {
            if (Stock.PriceList.ContainsKey(stockId))
            {
                var priceConfig = ProfileService.GetProfileConfig(Parent.Client.Nickname);
                var PayBool = Pay(Parent.Client.Nickname, stockId, priceConfig);
                ShopBool(Parent, PayBool, stockId);
            }
        }

        public static bool Pay(string Nickname, uint stockId, ProfileConfig priceConfig)
        {
            var price = Stock.PriceList[stockId];
            if (price.priceType == 0)
            {
                if (price.salePrice <= priceConfig.Rider.Cash)
                {
                    priceConfig.Rider.Cash -= price.salePrice;
                    ProfileService.Save(Nickname, priceConfig);
                    return true;
                }
            }
            else if (price.priceType == 1)
            {
                if (price.salePrice <= priceConfig.Rider.Lucci)
                {
                    priceConfig.Rider.Lucci -= price.salePrice;
                    ProfileService.Save(Nickname, priceConfig);
                    return true;
                }
            }
            else if (price.priceType == 2)
            {
                if (price.salePrice <= priceConfig.Rider.TcCash)
                {
                    priceConfig.Rider.TcCash -= price.salePrice;
                    ProfileService.Save(Nickname, priceConfig);
                    return true;
                }
            }
            else if (price.priceType == 3)
            {
                if (price.salePrice <= priceConfig.Rider.Koin)
                {
                    priceConfig.Rider.Koin -= price.salePrice;
                    ProfileService.Save(Nickname, priceConfig);
                    return true;
                }
            }
            return false;
        }

        public static void ShopBool(SessionGroup Parent, bool Shop, uint stockId)
        {
            if (Shop)
            {
                using (OutPacket outPacket = new OutPacket("SpRepBuyItemPacket"))
                {
                    outPacket.WriteInt(0);
                    outPacket.WriteInt(0);
                    outPacket.WriteUInt(ProfileService.GetProfileConfig(Parent.Client.Nickname).Rider.Lucci);
                    outPacket.WriteHexString("00 00 00 00");
                    outPacket.WriteUInt(ProfileService.GetProfileConfig(Parent.Client.Nickname).Rider.Koin);
                    outPacket.WriteHexString("00 00 00 00 00 00 00 00 00 00 00 00 00");
                    Parent.Client.Send(outPacket);
                }
                GetStockItem(Parent, stockId);
            }
            else
            {
                using (OutPacket outPacket = new OutPacket("SpRepBuyItemPacket"))
                {
                    outPacket.WriteInt(1);
                    outPacket.WriteInt(0);
                    outPacket.WriteUInt(ProfileService.GetProfileConfig(Parent.Client.Nickname).Rider.Lucci);
                    outPacket.WriteHexString("00 00 00 00");
                    outPacket.WriteUInt(ProfileService.GetProfileConfig(Parent.Client.Nickname).Rider.Koin);
                    outPacket.WriteHexString("00 00 00 00 00 00 00 00 00 00 00 00 00");
                    Parent.Client.Send(outPacket);
                }
            }
        }

        public static void AddUseKart(SessionGroup Parent, ushort Kart)
        {
            ushort kartid = ProfileService.GetProfileConfig(Parent.Client.Nickname)?.RiderItem?.Set_Kart ?? 0;
            if (kartid == 0)
                kartid = Kart;
            AddNewKart(Parent, kartid);
        }

        public static void AddNewKart(SessionGroup Parent, ushort Kart)
        {
            string Nickname = Parent.Client.Nickname;
            if (!FileName.FileNames.ContainsKey(Nickname))
            {
                FileName.Load(Nickname);
            }
            var filename = FileName.FileNames[Nickname];
            var newkart = new List<NewKart>();
            if (File.Exists(filename.NewKart_LoadFile))
            {
                newkart = JsonHelper.DeserializeNoBom<List<NewKart>>(filename.NewKart_LoadFile) ?? new List<NewKart>();
            }
            ushort newsn = newkart.Any(kart => kart.KartID == Kart) ? (ushort)newkart.Where(kart => kart.KartID == Kart).Max(kart => kart.KartSN) : (ushort)1;
            var addkart = new NewKart { KartID = Kart, KartSN = (ushort)(newsn + 1) };
            newkart.Add(addkart);
            File.WriteAllText(filename.NewKart_LoadFile, JsonHelper.Serialize(newkart));
            using (OutPacket outPacket = new OutPacket("PrRequestKartInfoPacket"))
            {
                outPacket.WriteByte(1);
                outPacket.WriteInt(1);
                outPacket.WriteShort(3);
                outPacket.WriteUShort(addkart.KartID);
                outPacket.WriteUShort(addkart.KartSN);
                outPacket.WriteUShort(1);//数量
                outPacket.WriteShort(0);
                outPacket.WriteShort(-1);
                outPacket.WriteShort(0);
                outPacket.WriteShort(0);
                outPacket.WriteShort(0);
                Parent.Client.Send(outPacket);
            }
        }

        /**
         * 读取指定昵称的NewItem列表
         * @param Nickname 昵称
         */
        public static List<NewItem> LoadNewItem(fileName filename)
        {
            if (!File.Exists(filename.NewItem_LoadFile))
            {
                return new List<NewItem>();
            }
            return JsonHelper.DeserializeNoBom<List<NewItem>>(filename.NewItem_LoadFile) ?? new List<NewItem>();
        }

        /**
         * 删除已到期的道具并保存到 NewItem.json
         * @param Nickname 昵称
         * @return 删除到期道具后的列表（endTime为DateTime.MinValue表示无期限，不会被删除）
         */
        public static List<NewItem> DelExpiredNewItem(string Nickname)
        {
            if (!FileName.FileNames.ContainsKey(Nickname))
            {
                FileName.Load(Nickname);
            }
            var filename = FileName.FileNames[Nickname];

            var newitem = LoadNewItem(filename);
            DateTime now = DateTime.Now;
            var expiredItems = newitem.Where(item => (item.endTime != DateTime.MinValue && item.endTime <= now) || item.itemCount < 1).ToList();
            if (expiredItems.Count > 0)
            {
                foreach (var item in expiredItems)
                {
                    newitem.Remove(item);
                }
                File.WriteAllText(filename.NewItem_LoadFile, JsonHelper.Serialize(newitem));
            }
            return newitem;
        }

        /**
         * 添加道具到 NewItem.json（添加前会先清除已到期的道具）
         * @param Nickname 昵称
         * @param Item 道具数据
         */
        public static void AddNewItem(string Nickname, item Item)
        {
            if (!FileName.FileNames.ContainsKey(Nickname))
            {
                FileName.Load(Nickname);
            }
            var filename = FileName.FileNames[Nickname];

            var newitem = DelExpiredNewItem(Nickname);

            if (Item.expireDay == 0)
            {
                // 无期限道具：存在无期限记录时累加数量
                var existingItem = newitem.FirstOrDefault(item => item.itemCatId == Item.itemCatId && item.itemId == Item.itemId && item.endTime == DateTime.MinValue);
                if (existingItem != null)
                {
                    existingItem.itemCount = (ushort)Math.Min(existingItem.itemCount + (int)Item.itemCount, ushort.MaxValue);
                    File.WriteAllText(filename.NewItem_LoadFile, JsonHelper.Serialize(newitem));
                    CreditItemCurrency(Nickname, Item);
                    return;
                }
            }
            else
            {
                // 有期限道具：不增加数量，仅在原endTime上叠加天数（续期）
                var existingItem = newitem.FirstOrDefault(item => item.itemCatId == Item.itemCatId && item.itemId == Item.itemId && item.endTime != DateTime.MinValue);
                if (existingItem != null)
                {
                    existingItem.endTime = existingItem.endTime.AddDays(Item.expireDay);
                    File.WriteAllText(filename.NewItem_LoadFile, JsonHelper.Serialize(newitem));
                    return;
                }
            }

            {
                newitem.Add(new NewItem
                {
                    itemCatId = Item.itemCatId,
                    itemId = Item.itemId,
                    itemCount = Item.itemCount,
                    endTime = Item.expireDay == 0 ? DateTime.MinValue : DateTime.Now.AddDays(Item.expireDay)
                });

                if (Item.itemCatId == 3)
                {
                    byte Grade = Kart.kartName.GetValueOrDefault(Item.itemId)?.grade ?? 0;
                    var kart = new KartSpec();
                    kart.GetKartSpec(Item.itemId);
                    if (kart.defaultExceedType > 0)
                    {
                        KartExcData.AddPartsList(Nickname, (short)Item.itemId, 0, 72, (short)kart.defaultEngineType, 0, 0);
                        KartExcData.AddPartsList(Nickname, (short)Item.itemId, 0, 73, (short)kart.defaultHandleType, 0, 0);
                        KartExcData.AddPartsList(Nickname, (short)Item.itemId, 0, 74, (short)kart.defaultWheelType, 0, 0);
                        KartExcData.AddPartsList(Nickname, (short)Item.itemId, 0, 75, (short)kart.defaultBoosterType, 0, 0);
                        KartExcData.AddPartsList(Nickname, (short)Item.itemId, 0, 0, (short)kart.defaultExceedType, 0, 0);
                    }
                    else if (Grade > 10)
                    {
                        KartExcData.AddPartsList(Nickname, (short)Item.itemId, 0, 63, 0, 0, 0);
                        KartExcData.AddPartsList(Nickname, (short)Item.itemId, 0, 64, 0, 0, 0);
                        KartExcData.AddPartsList(Nickname, (short)Item.itemId, 0, 65, 0, 0, 0);
                        KartExcData.AddPartsList(Nickname, (short)Item.itemId, 0, 66, 0, 0, 0);
                    }
                }
            }
            File.WriteAllText(filename.NewItem_LoadFile, JsonHelper.Serialize(newitem));
            CreditItemCurrency(Nickname, Item);
        }

        private static void CreditItemCurrency(string Nickname, item Item)
        {
            if (Item.itemId != 1 || (Item.itemCatId != 56 && Item.itemCatId != 62))
            {
                return;
            }

            var config = ProfileService.GetProfileConfig(Nickname);
            if (Item.itemCatId == 56)
            {
                config.Rider.Koin = (uint)Math.Min((long)config.Rider.Koin + Item.itemCount, uint.MaxValue);
            }
            else
            {
                config.Rider.Cash = (uint)Math.Min((long)config.Rider.Cash + Item.itemCount, uint.MaxValue);
            }
            ProfileService.Save(Nickname, config);
        }

        public static void DelNewKart(string Nickname, ushort ItemID, ushort SN)
        {
            if (!FileName.FileNames.ContainsKey(Nickname))
            {
                FileName.Load(Nickname);
            }
            var filename = FileName.FileNames[Nickname];

            var newkart = new List<NewKart>();
            if (File.Exists(filename.NewKart_LoadFile))
            {
                newkart = JsonHelper.DeserializeNoBom<List<NewKart>>(filename.NewKart_LoadFile) ?? new List<NewKart>();
                var targetItems = newkart.Where(kart => kart.KartID == ItemID && kart.KartSN == SN).ToList();
                foreach (var item in targetItems)
                {
                    newkart.Remove(item);
                }
                File.WriteAllText(filename.NewKart_LoadFile, JsonHelper.Serialize(newkart));
            }

            var newitem = new List<NewItem>();
            if (File.Exists(filename.NewItem_LoadFile))
            {
                newitem = JsonHelper.DeserializeNoBom<List<NewItem>>(filename.NewItem_LoadFile) ?? new List<NewItem>();
                var targetItems = newitem.Where(item => item.itemCatId == 3 && item.itemId == ItemID).ToList();
                foreach (var item in targetItems)
                {
                    newitem.Remove(item);
                }
                File.WriteAllText(filename.NewItem_LoadFile, JsonHelper.Serialize(newitem));
            }
        }

        public static void DelNewItem(string Nickname, ushort ItemType, ushort ItemID, ushort ItemCount = 0)
        {
            if (!FileName.FileNames.ContainsKey(Nickname))
            {
                FileName.Load(Nickname);
            }
            var filename = FileName.FileNames[Nickname];

            var newitem = new List<NewItem>();
            if (File.Exists(filename.NewItem_LoadFile))
            {
                newitem = JsonHelper.DeserializeNoBom<List<NewItem>>(filename.NewItem_LoadFile) ?? new List<NewItem>();
                var targetItems = newitem.Where(item => item.itemCatId == ItemType && item.itemId == ItemID).ToList();
                foreach (var item in targetItems)
                {
                    if (ItemCount == 0)
                    {
                        newitem.Remove(item);
                    }
                    else if (ItemCount > 0 && ItemCount <= item.itemCount)
                    {
                        item.itemCount -= ItemCount;
                    }
                }
                File.WriteAllText(filename.NewItem_LoadFile, JsonHelper.Serialize(newitem));
            }
        }

        public static void ItemAccumCard(SessionGroup Parent, ushort itemCatId, ushort itemId, ushort count)
        {
            var LucciConfig = ProfileService.GetProfileConfig(Parent.Client.Nickname);
            var AddLucci = LucciList.GetValueOrDefault(itemId, (uint)0) * count;
            LucciConfig.Rider.Lucci = (uint)Math.Min((long)(LucciConfig.Rider.Lucci + AddLucci), uint.MaxValue);
            using (OutPacket outPacket = new OutPacket("PrUseItemAccumCard"))
            {
                outPacket.WriteByte(0);
                outPacket.WriteUShort(itemCatId);
                outPacket.WriteUShort(itemId);
                outPacket.WriteUShort(count);
                outPacket.WriteUInt(LucciConfig.Rider.Lucci);
                outPacket.WriteUInt(AddLucci);
                Parent.Client.Send(outPacket);
            }
            ProfileService.Save(Parent.Client.Nickname, LucciConfig);
            DelNewItem(Parent.Client.Nickname, itemCatId, itemId, count);
        }
    }

    public class item
    {
        public ushort itemCatId { get; }
        public ushort itemId { get; }
        public ushort itemCount { get; }
        public double expireDay { get; }

        public item(ushort itemCatId, ushort itemId, ushort itemCount, double expireDay)
        {
            this.itemCatId = itemCatId;
            this.itemId = itemId;
            this.itemCount = itemCount;
            this.expireDay = expireDay;
        }
    }

    public class price
    {
        public byte priceType { get; }
        public uint salePrice { get; }

        public price(byte priceType, uint salePrice)
        {
            this.priceType = priceType;
            this.salePrice = salePrice;
        }
    }

    public class NewKart
    {
        public ushort KartID { get; set; } = 0;
        public ushort KartSN { get; set; } = 0;
    }

    public class NewItem
    {
        public ushort itemCatId { get; set; }
        public ushort itemId { get; set; }
        public ushort itemSn { get; set; } = 0;
        public ushort itemCount { get; set; }
        public DateTime endTime { get; set; }
    }
}
