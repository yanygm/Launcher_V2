using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using ExcData;
using KartRider.Common.Security;
using KartRider.IO.Packet;
using Profile;
using RiderData;
using KartRider.Logging;

namespace KartRider
{
    public class Keys
    {
        public uint first_val { get; set; }
        public uint second_val { get; set; }
        public string key1 { get; set; }
        public string key2 { get; set; }
    }

    public class Channel
    {
        public string Name { get; set; }
        public byte CreateSpeed { get; set; }
        /// <summary>内部基础模式（双人组队归一化为 3/4）</summary>
        public byte GameType { get; set; }
        /// <summary>下发给客户端的原始模式号（双人组队为 67/68）</summary>
        public byte WireGameType { get; set; }
        /// <summary>是否双人组队频道</summary>
        public bool DuoTeam { get; set; }
    }

    public static class GameSupport
    {
        public static List<List<short>> Dictionary = new List<List<short>>();
        public static List<int> scenario = new List<int>();
        public static XmlNodeList QuestParams;
        public static XElement questInfo;
        public static Dictionary<byte, Channel> Channels = new Dictionary<byte, Channel>();

        /// <summary>
        /// 官服 ChRequestChStaticReplyPacket 抓包里有、但 channel.xml 有效节点里没有的频道。
        /// 名称与顺序来自官服抓包（80 个频道 vs channel.xml 24 个有效节点）；
        /// gameType/createSpeed 取自官服 channel.xml 注释块中的历史频道定义（44 个），
        /// 其余 13 个由 grandprixSeason.xml / TierMatching.xml / gameConfig.xml 及模式枚举补全。
        /// </summary>
        public struct ExtraChannel
        {
            public string Name;
            public byte GameType;
            public byte CreateSpeed;

            public ExtraChannel(string name, byte gameType, byte createSpeed)
            {
                Name = name;
                GameType = gameType;
                CreateSpeed = createSpeed;
            }
        }

        public static readonly ExtraChannel[] ExtraChannels = new ExtraChannel[]
        {
            new ExtraChannel("club", 1, 7),
        };

        /// <summary>
        /// 读取 channel.xml 中的全部 Channel 定义，包括 <!-- --> 注释里的历史频道，
        /// 且完全忽略 openPeriod（不按开放时间筛选）。
        /// 按文件出现顺序编号，同名只取第一次出现的定义；
        /// 注释里的 ch* 占位项没有 gameType/createSpeed，跳过。
        /// </summary>
        public static void LoadChannelsFromXml(byte[] data)
        {
            string text = DecodeXmlText(StripXmlBom(data));
            if (string.IsNullOrEmpty(text))
            {
                Log.Debug("[Channel] channel.xml 解码失败，未加载任何频道");
                return;
            }

            Channels.Clear();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int index = 1;
            foreach (Match match in Regex.Matches(text, @"<Channel\b[^>]*>", RegexOptions.IgnoreCase))
            {
                Match nameMatch = Regex.Match(match.Value, @"\bname\s*=\s*(['""])(?<v>[^'""]*)\1", RegexOptions.IgnoreCase);
                if (!nameMatch.Success) continue;
                string name = nameMatch.Groups["v"].Value.Trim();
                if (name.Length == 0 || !seen.Add(name)) continue;

                Match gameTypeMatch = Regex.Match(match.Value, @"\bgameType\s*=\s*(['""])(?<v>[^'""]*)\1", RegexOptions.IgnoreCase);
                Match createSpeedMatch = Regex.Match(match.Value, @"\bcreateSpeed\s*=\s*(['""])(?<v>[^'""]*)\1", RegexOptions.IgnoreCase);
                string gameTypeText = gameTypeMatch.Success ? gameTypeMatch.Groups["v"].Value : "";
                string createSpeedText = createSpeedMatch.Success ? createSpeedMatch.Groups["v"].Value : "";
                if (!byte.TryParse(gameTypeText, out byte gameType) || !byte.TryParse(createSpeedText, out byte createSpeed))
                {
                    Log.Debug($"[Channel] {name} 缺少 gameType/createSpeed，跳过");
                    continue;
                }

                Channels[(byte)index] = new Channel
                {
                    Name = name,
                    CreateSpeed = createSpeed,
                    GameType = DuoTeamMode.ToBaseGameType(gameType),
                    WireGameType = gameType,
                    DuoTeam = DuoTeamMode.IsDuoGameType(gameType),
                };
                if (index < byte.MaxValue) index++;
            }
            Log.Info($"[Channel] channel.xml 全量加载（含注释、忽略 openPeriod）：{Channels.Count} 个");
            EnsureExtraChannels();
        }

        /// <summary>
        /// Rho.cs 读完 channel.xml 后调用：把抓包里有、xml 里没有的频道补齐。
        /// 按名称去重（同名跳过），新频道追加到 Channels 末尾，不打乱已有序号。
        /// </summary>
        public static void EnsureExtraChannels()
        {
            byte next = 1;
            foreach (var kv in Channels)
            {
                if (kv.Key >= next)
                {
                    next = (byte)(kv.Key + 1);
                }
            }
            foreach (var extra in ExtraChannels)
            {
                bool exists = false;
                foreach (var kv in Channels)
                {
                    if (kv.Value.Name == extra.Name)
                    {
                        exists = true;
                        break;
                    }
                }
                if (exists)
                {
                    continue;
                }
                Channels[next++] = new Channel
                {
                    Name = extra.Name,
                    CreateSpeed = extra.CreateSpeed,
                    GameType = DuoTeamMode.ToBaseGameType(extra.GameType),
                    WireGameType = extra.GameType,
                    DuoTeam = DuoTeamMode.IsDuoGameType(extra.GameType),
                };
            }
            Log.Info($"[Channel] 补齐后共 {Channels.Count} 个频道（xml + 抓包补充）");
        }

        /// <summary>去掉重复的 XML BOM（FF FE FF FE），避免 XDocument.Load 抛异常。</summary>
        public static byte[] StripXmlBom(byte[] data)
        {
            if (data == null) return Array.Empty<byte>();
            int offset = 0;
            while (data.Length - offset >= 4 && data[offset] == 0xFF && data[offset + 1] == 0xFE
                   && data[offset + 2] == 0xFF && data[offset + 3] == 0xFE)
            {
                offset += 2;
            }
            if (offset == 0) return data;
            byte[] result = new byte[data.Length - offset];
            Buffer.BlockCopy(data, offset, result, 0, result.Length);
            return result;
        }

        /// <summary>
        /// 统一处理客户端 XML 的编码差异，返回可直接交给 XDocument.Load / XmlDocument.Load 的 UTF-8 字节：
        /// 兼容 UTF-8（带/不带 BOM）、UTF-16LE / UTF-16BE（带/不带 BOM）、重复 BOM，
        /// 并把 XML 声明里的 encoding 改写成 utf-8。
        /// 否则像「声明 utf-16 但没有 BOM」的文件会直接抛
        /// “There is no Unicode byte order mark. Cannot switch to Unicode.”。
        /// 非 XML（二进制）内容原样返回。
        /// </summary>
        public static byte[] NormalizeXmlEncoding(byte[] data)
        {
            if (data == null || data.Length == 0) return data ?? Array.Empty<byte>();
            data = StripXmlBom(data);
            if (!NeedsEncodingNormalize(data)) return data;

            string text = DecodeXmlText(data);
            if (string.IsNullOrEmpty(text)) return data;

            // 不是 XML（例如二进制资源）就原样返回，避免改坏其它数据
            string trimmed = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (trimmed.Length == 0 || trimmed[0] != '<') return data;

            return new UTF8Encoding(false).GetBytes(RewriteDeclarationToUtf8(text));
        }

        /// <summary>是否需要做编码归一化（已经是无 BOM 的 UTF-8 且声明也是 utf-8 时直接跳过）。</summary>
        private static bool NeedsEncodingNormalize(byte[] data)
        {
            if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF) return true;
            if (data.Length >= 2 && ((data[0] == 0xFF && data[1] == 0xFE) || (data[0] == 0xFE && data[1] == 0xFF))) return true;
            if (IsUtf16WithoutBom(data)) return true;

            int sample = Math.Min(data.Length, 256);
            string head = Encoding.ASCII.GetString(data, 0, sample);
            int encodingIndex = head.IndexOf("encoding", StringComparison.OrdinalIgnoreCase);
            if (encodingIndex < 0) return false;
            string rest = head.Substring(encodingIndex, Math.Min(head.Length - encodingIndex, 40)).ToLowerInvariant();
            return !rest.Contains("utf-8");
        }

        /// <summary>无 BOM 时用零字节比例判断是否为 UTF-16（XML 里 ASCII 居多，UTF-16 会有一半 0 字节）。</summary>
        private static bool IsUtf16WithoutBom(byte[] data)
        {
            int sample = Math.Min(data.Length, 512);
            if (sample < 4) return false;
            int zeros = 0;
            for (int i = 0; i < sample; i++)
            {
                if (data[i] == 0) zeros++;
            }
            return zeros * 8 >= sample;
        }

        /// <summary>按字节特征解码 XML 文本（BOM → 无 BOM 的 UTF-16 → UTF-8）。</summary>
        private static string DecodeXmlText(byte[] data)
        {
            int offset = 0;
            Encoding encoding;
            if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            {
                encoding = new UTF8Encoding(false);
                offset = 3;
            }
            else if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
            {
                encoding = Encoding.Unicode;
                offset = 2;
            }
            else if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF)
            {
                encoding = Encoding.BigEndianUnicode;
                offset = 2;
            }
            else if (IsUtf16WithoutBom(data))
            {
                // 大端时首字节是 0（"<\0" 是 LE，"\0<" 是 BE）
                encoding = data[0] == 0 ? Encoding.BigEndianUnicode : Encoding.Unicode;
            }
            else
            {
                encoding = new UTF8Encoding(false);
            }

            try
            {
                return encoding.GetString(data, offset, data.Length - offset).TrimStart('\uFEFF');
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        /// <summary>把 XML 声明里的 encoding 统一改写为 utf-8（没有声明则原样返回）。</summary>
        private static string RewriteDeclarationToUtf8(string text)
        {
            int start = text.IndexOf("<?xml", StringComparison.OrdinalIgnoreCase);
            if (start < 0) return text;
            int end = text.IndexOf("?>", start, StringComparison.Ordinal);
            if (end < 0) return text;

            string declaration = text.Substring(start, end - start);
            int encodingIndex = declaration.IndexOf("encoding", StringComparison.OrdinalIgnoreCase);
            if (encodingIndex < 0) return text;

            int quoteStart = declaration.IndexOfAny(new[] { '"', '\'' }, encodingIndex);
            if (quoteStart < 0) return text;
            char quote = declaration[quoteStart];
            int quoteEnd = declaration.IndexOf(quote, quoteStart + 1);
            if (quoteEnd < 0) return text;

            string newDeclaration = declaration.Substring(0, quoteStart + 1) + "utf-8" + declaration.Substring(quoteEnd);
            return text.Substring(0, start) + newDeclaration + text.Substring(end);
        }

        public static bool IsDuoTeamChannel(byte channelIndex) =>
            Channels.TryGetValue(channelIndex, out var ch) && ch.DuoTeam;

        /// <summary>
        /// 取频道配置（channel.xml）。不存在的序号返回 null。
        ///
        /// Channels 的键从 1 开始，而客户端各处下发的频道序号基准并不统一
        /// （PqChannelSwitch 会先 -1，PqChannelMovein 直接存原始值），
        /// 所以这里先按原值查，查不到再按 -1 兜底，避免频道语义整体错位导致
        /// 双人组队频道/模式识别不出来。
        /// </summary>
        public static Channel GetChannelInfo(int channelIndex)
        {
            if (channelIndex < 0 || channelIndex > 255)
            {
                return null;
            }
            if (Channels.TryGetValue((byte)channelIndex, out var ch))
            {
                return ch;
            }
            if (channelIndex > 0 && Channels.TryGetValue((byte)(channelIndex - 1), out ch))
            {
                return ch;
            }
            return null;
        }

        public static Keys[] keys = new Keys[]
        {
            new Keys { first_val = 2919676295, second_val = 263300380, key1 = "QyvKvO60jogWDupzJ7gm0kRQdooFjWRjSjlq0gu/x2k=", key2 = "GXQstj1A95XiHvjrOGuPkzdyL+7qxETl/cPlUZk2KA4=" },
            new Keys { first_val = 3595571486, second_val = 2168420743, key1 = "+B1K8NAOvJd3cXFieRWTkRNj2rlv2qVmALSUdXFpNl0=", key2 = "TwKtPFLx+3AuKg5PFa021r3hKyFDK2sFBzQJJCI26wA=" },
            new Keys { first_val = 3059596768, second_val = 1772034572, key1 = "DI5gSCYZrEcZjR4fma5gSevvLBGSzKMoOPl7ZHDmfgA=", key2 = "bLV2VEcHkS8SrZVuPwitWN+I2851xwVEr+UBEzcYz+8=" },
            new Keys { first_val = 1412439591, second_val = 684842217, key1 = "nd65IIry0ZcguC7Ra8Ufby5xJmqMaXNXojL3OidbrsE=", key2 = "EmEHRGaDmK6Yz0GxPOVtloXvzSdYyNaQdIA/OWQez/U=" },
            new Keys { first_val = 1183929409, second_val = 4001694798, key1 = "jQre/0PRqRZ0oFW1u4jx1rj41LP+clRw2EhJ96Tfo0I=", key2 = "Hkk73+2YbVVquYu44C5jzbUwQ9XiBAs9QOdarBWspwE=" },
            new Keys { first_val = 2031112783, second_val = 2190302224, key1 = "5wpYhubc/NxIqTklY0UoZNu7ZaCRr8Zypw32i1PiHfs=", key2 = "HxjlBMdgLG97tWeLkzJ/1eWpNfDLz56z3FQTl72AecU=" },
            new Keys { first_val = 3640782532, second_val = 2489762877, key1 = "ComjZh2R0y82PVv25nzqrcqnusvQbGfngimO69PO7bc=", key2 = "pQ04kPHlUS67of2l4D3rukfTsJrSB15G4NtoAx+X8ec=" },
            new Keys { first_val = 912740103, second_val = 3754337362, key1 = "A7H8oUUAoWg65+rFF8h9xcr/aiYwecEfNQyGNF5WHhs=", key2 = "ycsTsKSzTxbOraG5PrjtBWP81YCor02tCxJquIl+5NM=" }
        };

        /// <summary>
        /// 挑一组握手密钥，并给出双方约定的帧 IV（客户端用 <c>first_val ^ second_val</c>）。
        ///
        /// 注意：**必须先拿到 IV、把会话的 RIV/SIV 设好，再调 <see cref="SendFirstMessage"/>**。
        /// 发包是异步的（入队后由发送线程写出），包可能先到客户端、客户端立刻回一个加密帧，
        /// 而此时服务端还停在 RIV=0 就会把加密数据按「明文帧」解析 →
        /// 报「非法明文帧长」并断开，客户端表现就是掉线（2026-11-17 11:19 切频道复现）。
        /// </summary>
        public static Keys PickFirstMessageKeys(out uint iv)
        {
            Random random = new Random();
            Keys key = keys[random.Next(keys.Length)];
            iv = key.first_val ^ key.second_val;
            return key;
        }

        /// <summary>下发 PcFirstMessage（首消息）。调用前会话的 RIV/SIV 必须已经设成对应的 IV。</summary>
        public static void SendFirstMessage(SessionGroup Parent, Keys key)
        {
            string updateUrl = ProfileService.SettingConfig.PatchUrl;
            ushort ClientVersion = ProfileService.SettingConfig.ClientVersion;
            using (OutPacket outPacket = new OutPacket("PcFirstMessage"))
            {
                outPacket.WriteUShort(ProfileService.SettingConfig.LocaleID);
                outPacket.WriteUShort(1);
                outPacket.WriteUShort(ClientVersion);
                outPacket.WriteString(updateUrl);
                outPacket.WriteUInt(key.first_val);
                outPacket.WriteUInt(key.second_val);
                outPacket.WriteByte((byte)ProfileService.SettingConfig.nClientLoc);
                outPacket.WriteString(key.key1);
                outPacket.WriteBytes(new byte[31]);
                outPacket.WriteString(key.key2);
                Parent.Client.Send(outPacket);
            }
        }

        public static void PrGetGameOption(SessionGroup Parent, string Nickname)
        {
            var config = ProfileService.GetProfileConfig(Nickname);
            if (config?.GameOption == null)
            {
                Log.Info($"[PrGetGameOption] Warning: ProfileConfig or GameOption is null for {Nickname}");
                return;
            }
            using (OutPacket outPacket = new OutPacket("PrGetGameOption"))
            {
                outPacket.WriteFloat(config.GameOption.Set_BGM);
                outPacket.WriteFloat(config.GameOption.Set_Sound);
                outPacket.WriteByte(config.GameOption.Main_BGM);
                outPacket.WriteByte(config.GameOption.Sound_effect);
                outPacket.WriteByte(config.GameOption.Full_screen);
                outPacket.WriteByte(config.GameOption.ShowMirror);
                outPacket.WriteByte(config.GameOption.ShowOtherPlayerNames);
                outPacket.WriteByte(config.GameOption.ShowOutlines);
                outPacket.WriteByte(config.GameOption.ShowShadows);
                outPacket.WriteByte(config.GameOption.HighLevelEffect);
                outPacket.WriteByte(config.GameOption.MotionBlurEffect);
                outPacket.WriteByte(config.GameOption.MotionDistortionEffect);
                outPacket.WriteByte(config.GameOption.HighEndOptimization);
                outPacket.WriteByte(config.GameOption.AutoReady);
                outPacket.WriteByte(config.GameOption.PropDescription);
                outPacket.WriteByte(config.GameOption.VideoQuality);
                outPacket.WriteByte(config.GameOption.BGM_Check);
                outPacket.WriteByte(config.GameOption.Sound_Check);
                outPacket.WriteByte(config.GameOption.ShowHitInfo);
                outPacket.WriteByte(config.GameOption.AutoBoost);
                outPacket.WriteByte(config.GameOption.GameType);
                outPacket.WriteByte(config.GameOption.SetGhost);
                outPacket.WriteByte(config.GameOption.SpeedType);
                outPacket.WriteByte(config.GameOption.RoomChat);
                outPacket.WriteByte(config.GameOption.DrivingChat);
                outPacket.WriteByte(config.GameOption.ShowAllPlayerHitInfo);
                outPacket.WriteByte(config.GameOption.ShowTeamColor);
                outPacket.WriteByte(config.GameOption.Set_screen);
                // outPacket.WriteByte(config.GameOption.HideCompetitiveRank);
                outPacket.WriteString(config.GameOption.QuickMsg.GetValueOrDefault(0) ?? "", false);
                outPacket.WriteString(config.GameOption.QuickMsg.GetValueOrDefault(1) ?? "", false);
                outPacket.WriteString(config.GameOption.QuickMsg.GetValueOrDefault(2) ?? "", false);
                outPacket.WriteString(config.GameOption.QuickMsg.GetValueOrDefault(3) ?? "", false);
                outPacket.WriteString(config.GameOption.QuickMsg.GetValueOrDefault(4) ?? "", false);
                outPacket.WriteString(config.GameOption.QuickMsg.GetValueOrDefault(5) ?? "", false);
                outPacket.WriteString(config.GameOption.QuickMsg.GetValueOrDefault(6) ?? "", false);
                outPacket.WriteString(config.GameOption.QuickMsg.GetValueOrDefault(7) ?? "", false);
                outPacket.WriteString(config.GameOption.QuickMsg.GetValueOrDefault(8) ?? "", false);
                outPacket.WriteString(config.GameOption.QuickMsg.GetValueOrDefault(9) ?? "", false);
                outPacket.WriteString(config.GameOption.TeamQuickMsg.GetValueOrDefault(0) ?? "", false);
                outPacket.WriteString(config.GameOption.TeamQuickMsg.GetValueOrDefault(1) ?? "", false);
                outPacket.WriteString(config.GameOption.TeamQuickMsg.GetValueOrDefault(2) ?? "", false);
                outPacket.WriteString(config.GameOption.TeamQuickMsg.GetValueOrDefault(3) ?? "", false);
                outPacket.WriteString(config.GameOption.TeamQuickMsg.GetValueOrDefault(4) ?? "", false);
                outPacket.WriteString(config.GameOption.TeamQuickMsg.GetValueOrDefault(5) ?? "", false);
                outPacket.WriteString(config.GameOption.TeamQuickMsg.GetValueOrDefault(6) ?? "", false);
                outPacket.WriteString(config.GameOption.TeamQuickMsg.GetValueOrDefault(7) ?? "", false);
                outPacket.WriteString(config.GameOption.TeamQuickMsg.GetValueOrDefault(8) ?? "", false);
                outPacket.WriteString(config.GameOption.TeamQuickMsg.GetValueOrDefault(9) ?? "", false);
                Parent.Client.Send(outPacket);
            }
        }

        public static void ChRequestChStaticReplyPacket(SessionGroup Parent)
        {
            // 一次性把频道表打出来：排查「房间列表看不到/双人组队频道是哪个」时最需要的原始信息
            if (Channels.Count > 0)
            {
                var sb = new StringBuilder();
                foreach (var c in Channels)
                {
                    sb.Append($"{c.Key}:{c.Value.Name}(gameType={c.Value.WireGameType},duo={c.Value.DuoTeam}) | ");
                }
                Log.Info($"[Channel] 共 {Channels.Count} 个频道 -> {sb}");
            }

            byte[] ChannelData = Array.Empty<byte>();
            using (OutPacket outPacket = new OutPacket("ChRequestChStaticReplyPacket"))
            {
                using (OutPacket oPacket = new OutPacket())
                {
                    oPacket.WriteInt(Channels.Count);
                    foreach (var channel in Channels)
                    {
                        oPacket.WriteByte((byte)(channel.Key + 1));
                        oPacket.WriteString(channel.Value.Name);
                    }

                    oPacket.WriteInt(Channels.Count);
                    foreach (var channel in Channels)
                    {
                        oPacket.WriteByte(channel.Key);
                        oPacket.WriteByte();
                        oPacket.WriteString(channel.Value.Name);
                        oPacket.WriteByte((byte)(channel.Key + 1));
                        oPacket.WriteInt();
                    }
                    ChannelData = oPacket.ToArray();
                }
                outPacket.WriteBool(true);
                byte[] ChannelDataEncode = KREncodedBlock.Encode(ChannelData, KREncodedBlock.EncodeFlag.ZLib, null);
                outPacket.WriteInt(ChannelDataEncode.Length);
                outPacket.WriteBytes(ChannelDataEncode);
                Parent.Client.Send(outPacket);
            }
        }

        public static void PrDynamicCommand(SessionGroup Parent)
        {
            using (OutPacket outPacket = new OutPacket("PrDynamicCommand"))
            {
                outPacket.WriteByte(0);
                Parent.Client.Send(outPacket);
            }
        }

        public static void PrQuestUX2ndPacket(OutPacket outPacket)
        {
            List<uint> quest = new List<uint>();
            if (QuestParams != null && QuestParams.Count > 0)
            {
                foreach (XmlNode xn in QuestParams)
                {
                    XmlElement xe = (XmlElement)xn;
                    uint id = uint.Parse(xe.GetAttribute("id"));
                    if (!(quest.Contains(id)))
                    {
                        quest.Add(id);
                    }
                }
            }

            List<uint> ids = new List<uint>();
            if (questInfo != null)
            {
                string period = questInfo.Attribute("seasonPeriod")?.Value;
                string seasonId = questInfo.Attribute("seasonId")?.Value;
                int? elapsedDay = GetSeasonElapsedDay(period);
                if (elapsedDay != null && !string.IsNullOrEmpty(seasonId))
                {
                    int setCount = int.MaxValue;
                    if (int.TryParse(questInfo.Attribute("setCount")?.Value, out int parsedCount) && parsedCount > 0)
                    {
                        setCount = parsedCount;
                    }

                    // 任务组按周刷新（不是按天）：通行证每 7 天换一批任务，每周一次性下发 7 组。
                    // 赛季 14 天 / setCount 14 组 = 2 周 × 7 组，组号就是 QuestSet id，逐周连续递增（1~7、8~14）。
                    // ID 拼接没有额外偏移：1{seasonId}00{组号:D2}{序号:D2}，
                    //   seasonId=54 第 2 周 = 组 8~14 → 154000801 … 154001403。
                    // 官方抓包里出现的 154001001…154001403 就是这批里的组 10~14（组 8、9 应在本周早些时候已完成）。
                    int weekIndex = Math.Max(elapsedDay.Value, 0) / 7;
                    int startSet = Math.Min(weekIndex * 7 + 1, setCount);
                    int endSet = Math.Min(startSet + 6, setCount);

                    HashSet<uint> seen = new HashSet<uint>();
                    for (int group = startSet; group <= endSet; group++)
                    {
                        for (int index = 1; index <= 3; index++)
                        {
                            if (uint.TryParse($"1{seasonId}00{group:D2}{index:D2}", out uint id) && seen.Add(id))
                            {
                                ids.Add(id);
                            }
                        }
                    }
                }
            }

            int All_Quest = quest.Count + ids.Count;
            Log.Info($"[Quest] 任务列表 {All_Quest} 条（QuestAutomation={quest.Count}, kartPass={ids.Count}）");
            outPacket.WriteInt(All_Quest);
            foreach (var item in quest)
            {
                outPacket.WriteUInt(item);
                outPacket.WriteUInt(item);
                outPacket.WriteInt(0);
                outPacket.WriteShort(-1);
                outPacket.WriteShort(0);
                outPacket.WriteInt(0);
                outPacket.WriteInt(0);
                outPacket.WriteInt(1);
                outPacket.WriteInt(0);
                outPacket.WriteByte(0);
            }
            foreach (var item in ids)
            {
                outPacket.WriteUInt(item);
                outPacket.WriteUInt(item);
                outPacket.WriteInt(0);
                outPacket.WriteShort(-1);
                outPacket.WriteShort(0);
                outPacket.WriteInt(0);
                outPacket.WriteInt(0);
                outPacket.WriteInt(1);
                outPacket.WriteInt(0);
                outPacket.WriteByte(0);
            }
        }

        public static void GetRider(string Nickname, OutPacket outPacket)
        {
            var config = ProfileService.GetProfileConfig(Nickname);
            if (config?.RiderItem == null)
            {
                // 档案缺失：使用 RiderItemData 默认初始数据补齐，保证包结构完整，避免畸形包影响其他玩家
                Log.Info($"[GetRider] Warning: ProfileConfig or RiderItem is null for {Nickname}, writing default rider data");
                WriteRiderItem(new RiderItemData(), outPacket);
                return;
            }
            // RP 赛：本局分配到的那辆车替换装备块里的 Set_Kart / Set_KartSN
            // （官服抓包确认：赛前重发槽位时就是把 Set_Kart 换掉，SN 多为 0）
            bool hasRpKart = false;
            ushort rpKartId = 0;
            RpKartAssign rpAssign = default;
            try
            {
                int rpRoomId = RoomManager.TryGetRoomId(Nickname);
                var rpRoom = rpRoomId != -1 ? RoomManager.GetRoom(rpRoomId) : null;
                if (rpRoom != null && rpRoom.IsRpRoom && rpRoom.RpKarts.TryGetValue(Nickname, out var assign))
                {
                    hasRpKart = true;
                    rpKartId = assign.KartId;
                    rpAssign = assign;
                }
            }
            catch
            {
            }

            WriteRiderItem(config.RiderItem, outPacket, hasRpKart, rpKartId, rpAssign);
        }

        /// <summary>
        /// 按固定字段顺序写入装备数据（30×UShort + 1×Byte + 7×UShort）。
        /// </summary>
        static void WriteRiderItem(RiderItemData item, OutPacket outPacket, bool overrideKart = false,
                                   ushort overrideKartId = 0, RpKartAssign rp = default)
        {
            outPacket.WriteUShort(item.Set_Character);
            outPacket.WriteUShort(item.Set_Paint);
            outPacket.WriteUShort(overrideKart ? overrideKartId : item.Set_Kart);
            outPacket.WriteUShort(item.Set_Plate);
            outPacket.WriteUShort(overrideKart && rp.GoggleId != 0 ? rp.GoggleId : item.Set_Goggle);
            outPacket.WriteUShort(overrideKart && rp.BalloonId != 0 ? rp.BalloonId : item.Set_Balloon);
            outPacket.WriteUShort(item.Set_Unknown1);
            outPacket.WriteUShort(overrideKart && rp.HeadBandId != 0 ? rp.HeadBandId : item.Set_HeadBand);
            outPacket.WriteUShort(item.Set_HeadPhone);
            outPacket.WriteUShort(item.Set_HandGearL);
            outPacket.WriteUShort(item.Set_Unknown2);
            outPacket.WriteUShort(item.Set_Uniform);
            outPacket.WriteUShort(item.Set_Decal);
            outPacket.WriteUShort(overrideKart && rp.PetNormalId != 0 ? rp.PetNormalId : item.Set_Pet);
            outPacket.WriteUShort(overrideKart && rp.PetId != 0 ? rp.PetId : item.Set_FlyingPet);
            outPacket.WriteUShort(item.Set_Aura);
            outPacket.WriteUShort(item.Set_SkidMark);
            outPacket.WriteUShort(item.Set_SpecialKit);
            outPacket.WriteUShort(item.Set_RidColor);
            outPacket.WriteUShort(item.Set_BonusCard);
            outPacket.WriteUShort(item.Set_BossModeCard);
            outPacket.WriteUShort(item.Set_KartPlant1);
            outPacket.WriteUShort(item.Set_KartPlant2);
            outPacket.WriteUShort(item.Set_KartPlant3);
            outPacket.WriteUShort(item.Set_KartPlant4);
            outPacket.WriteUShort(item.Set_Unknown3);
            outPacket.WriteUShort(item.Set_FishingPole);
            outPacket.WriteUShort(item.Set_Tachometer);
            outPacket.WriteUShort(item.Set_Dye);
            outPacket.WriteUShort(overrideKart ? (ushort)0 : item.Set_KartSN);
            outPacket.WriteByte(item.Set_Unknown4);
            outPacket.WriteUShort(item.Set_KartCoating);
            outPacket.WriteUShort(item.Set_KartTailLamp);
            outPacket.WriteUShort(item.Set_slotBg);
            outPacket.WriteUShort(item.Set_KartCoating12);
            outPacket.WriteUShort(item.Set_KartTailLamp12);
            outPacket.WriteUShort(item.Set_KartBoosterEffect12);
            outPacket.WriteUShort(item.Set_Unknown5);
        }

        public static void PrGetRiderInfo(string nickname, SessionGroup Parent)
        {
            uint UserID = ClientManager.GetUserNO(nickname);
            // 驾照面板/玩家资料里的等级来自这里：先做一次 PRO 周期滚动，
            // 保证跨周期没打完当期两关的玩家在这里就已经退回 L1。
            RiderData.RiderSchool.SyncProLicense(nickname);
            var config = ProfileService.GetProfileConfig(nickname);
            if (config?.Rider == null)
            {
                Log.Info($"[PrGetRiderInfo] Warning: ProfileConfig or Rider is null for {nickname}");
                return;
            }
            using (OutPacket outPacket = new OutPacket("PrGetRiderInfo"))
            {
                outPacket.WriteByte(1);
                outPacket.WriteUInt(UserID);
                outPacket.WriteString(nickname);
                outPacket.WriteString(nickname);
                outPacket.WriteDateTime(DateTime.Now);
                GameSupport.GetRider(nickname, outPacket);
                outPacket.WriteString(config.Rider.Card);
                outPacket.WriteUInt(config.Rider.RP);
                outPacket.WriteInt(0);
                outPacket.WriteByte(config.Rider.LicenseLevel);//Licenses（玩家真实驾照等级）
                outPacket.WriteDateTime(DateTime.Now);
                outPacket.WriteBytes(new byte[17]);
                outPacket.WriteShort(config.Rider.Emblem1);
                outPacket.WriteShort(config.Rider.Emblem2);
                outPacket.WriteShort(0);
                outPacket.WriteString(config.Rider.RiderIntro);
                outPacket.WriteInt(config.Rider.Premium);
                outPacket.WriteByte(1);
                if (config.Rider.Premium == 0)
                    outPacket.WriteInt(0);
                else if (config.Rider.Premium == 1)
                    outPacket.WriteInt(10000);
                else if (config.Rider.Premium == 2)
                    outPacket.WriteInt(30000);
                else if (config.Rider.Premium == 3)
                    outPacket.WriteInt(60000);
                else if (config.Rider.Premium == 4)
                    outPacket.WriteInt(120000);
                else if (config.Rider.Premium == 5)
                    outPacket.WriteInt(200000);
                else
                    outPacket.WriteInt(0);
                // Logo 可以是 0，是否入会以及展示内容全部以俱乐部存储为准
                ClubInfo club = ClubStore.GetByNickname(nickname);
                if (club == null)
                {
                    outPacket.WriteInt(0);
                    outPacket.WriteInt(0);
                    outPacket.WriteInt(0);
                    outPacket.WriteString("");
                }
                else
                {
                    outPacket.WriteUInt(club.Id);
                    outPacket.WriteInt(club.Logo);
                    outPacket.WriteInt(club.Line);
                    outPacket.WriteString(club.Name);
                }
                outPacket.WriteInt(0);
                outPacket.WriteByte(config.Rider.Ranker);
                outPacket.WriteBytes(new byte[33]);
                Parent.Client.Send(outPacket);
            }
        }

        public static void PrCheckMyClubStatePacket(SessionGroup Parent, string Nickname)
        {
            // 以前 config/Rider 为空时直接 return，客户端等不到应答会卡住；
            // 现在即使读不到资料也继续走下面的空俱乐部分支回包。
            var config = ProfileService.GetProfileConfig(Nickname);
            if (config?.Rider == null)
            {
                Log.Warn($"[PrCheckMyClubStatePacket] ProfileConfig or Rider is null for {Nickname}，回空俱乐部状态");
            }
            ClubInfo club = ClubStore.GetByNickname(Nickname);
            var server = MultyPlayer.GetServerEndPoint(Parent);
            using (OutPacket outPacket = new OutPacket("PrCheckMyClubStatePacket"))
            {
                if (club == null)
                {
                    outPacket.WriteInt(0);
                    outPacket.WriteString("");
                    outPacket.WriteInt(0);
                    outPacket.WriteInt(0);
                    // 未入会时此字段区分无申请（0）与待审批（1），俱乐部 ID 仍为 0。
                    outPacket.WriteShort(ClubStore.GetPendingApplication(Nickname) != null ? (short)1 : (short)0);
                    outPacket.WriteString("");
                    outPacket.WriteInt(0);
                    outPacket.WriteByte(0);
                }
                else
                {
                    outPacket.WriteUInt(club.Id);
                    outPacket.WriteString(club.Name);
                    outPacket.WriteInt(club.Logo);
                    outPacket.WriteInt(club.Line);
                    ClubMember self = club.Members.Find(m => string.Equals(m.Nickname, Nickname, StringComparison.OrdinalIgnoreCase));
                    outPacket.WriteShort(self == null ? (short)0 : (short)self.Grade);
                    outPacket.WriteString(ClubStore.LeaderOf(club));
                    outPacket.WriteInt(club.Members.Count);
                    outPacket.WriteByte((byte)club.Level);
                }
                outPacket.WriteEndPoint(server.Address, (ushort)(ProfileService.SettingConfig.ServerPort + 2));
                Parent.Client.Send(outPacket);
            }
        }

        /// <summary>
        /// 向指定会话下发完整好友列表。
        /// repeat=false → PrGetMsgrFriendList（应答客户端的分页请求，尾部长 4 字节段号）
        /// repeat=true  → PrRepeatGetMsgrFriendList（服务端主动刷新，客户端整体替换列表）
        /// 官服实测：每隔 300 秒主动推一次 repeat 全量列表，所以主动刷新必须用 repeat 版，
        /// 用 Get 版客户端会当成"追加一段"，列表会出现重复条目。
        /// </summary>
        public static void SendMsgrFriendList(SessionGroup session, bool repeat = false)
        {
            if (session?.Client == null)
            {
                return;
            }
            string packetName = repeat ? "PrRepeatGetMsgrFriendList" : "PrGetMsgrFriendList";
            string self = session.Client.Nickname;
            var users = ClientManager.UserNOToNickname.Where(u => u.Value != self).ToList();

            // 尾部：Get 版多一个 int32 段号；Repeat 版没有
            void WriteTail(OutPacket p)
            {
                if (!repeat)
                {
                    p.WriteInt(0);
                }
                p.WriteByte(1);
                p.WriteBytes(new byte[8]);
            }

            // 3571：即使没有好友也必须回一次空列表，否则客户端会一直等
            if (users.Count == 0)
            {
                using (OutPacket emptyPacket = new OutPacket(packetName))
                {
                    emptyPacket.WriteInt(0);
                    emptyPacket.WriteInt(0);
                    emptyPacket.WriteHexString("00 00 00 00 01 00 00 00 00 00 00 00 00");
                    session.Client.Send(emptyPacket);
                }
                return;
            }

            for (int start = 0; start < users.Count; start += 100)
            {
                int take = Math.Min(100, users.Count - start);
                var segment = users.Skip(start).Take(take).ToList();
                using (OutPacket outPacket = new OutPacket(packetName))
                {
                    GetMsgrFriendList(outPacket, users.Count, segment);
                    WriteTail(outPacket);
                    session.Client.Send(outPacket);
                }
            }
            // 记下这个客户端现在名单里有哪些人（用于判断"新好友要不要单独补推"）
            ClientManager.MarkFriendListDelivered(self, users.Select(u => u.Key));
        }

        /// <summary>
        /// 只下发指定的若干好友（用于给老客户端补一个新上线的好友）。
        /// 客户端对主动推送是追加语义，所以这里只放"对方还没有的那一条"，
        /// 绝不能用它推整表。
        /// </summary>
        public static void SendMsgrFriendListOf(SessionGroup session, bool repeat, List<KeyValuePair<uint, string>> users)
        {
            if (session?.Client == null || users == null || users.Count == 0)
            {
                return;
            }
            string packetName = repeat ? "PrRepeatGetMsgrFriendList" : "PrGetMsgrFriendList";
            using (OutPacket outPacket = new OutPacket(packetName))
            {
                GetMsgrFriendList(outPacket, users.Count, users);
                if (!repeat)
                {
                    outPacket.WriteInt(0);
                }
                outPacket.WriteByte(1);
                outPacket.WriteBytes(new byte[8]);
                session.Client.Send(outPacket);
            }
        }

        public static void GetMsgrFriendList(OutPacket outPacket, int totalCount, List<KeyValuePair<uint, string>> segment)
        {
            outPacket.WriteInt(segment.Count);
            var OnlinePlayers = ClientManager.GetOnlinePlayers();
            foreach (var User in segment)
            {
                outPacket.WriteUInt(User.Key);
                outPacket.WriteString(User.Value);
                outPacket.WriteUInt(ProfileService.GetProfileConfig(User.Value)?.Rider?.RP ?? 0);
                outPacket.WriteHexString("00 00 00 00 00 00");
                if (OnlinePlayers.Contains(User.Value))
                {
                    outPacket.WriteByte(1);
                }
                else
                {
                    outPacket.WriteByte(0);
                }
                outPacket.WriteHexString("00 00 00 00 00");
            }
        }

        public static void RefreshRecommendFriendList(SessionGroup Parent, OutPacket outPacket)
        {
            var OnlinePlayers = ClientManager.GetOnlinePlayers()
                .Where(x => x != Parent.Client.Nickname)
                .OrderBy(x => Guid.NewGuid())
                .Take(10)
                .ToList();
            outPacket.WriteInt(OnlinePlayers.Count);
            foreach (var nickname in OnlinePlayers)
            {
                outPacket.WriteUInt(ClientManager.GetUserNO(nickname));
                outPacket.WriteString(nickname);
                outPacket.WriteUInt(ProfileService.GetProfileConfig(nickname)?.Rider?.RP ?? 0);
                outPacket.WriteHexString("00 00 00 00 00 00");
                outPacket.WriteHexString("F2 06 00 00 00 00");
            }
        }

        public static List<short> GetTuns(List<short> tunes, short Item)
        {
            short[] speed = { 103, 203, 303, 403, 503, 603, 703, 803, 903 };
            short[] item = { 10103, 10203, 10303, 10401, 10503, 10603, 10703, 10803, 10901, 11001, 11103, 11201, 11301, 11403, 11501, 11601, 11701, 11803, 11903, 12003 };
            short[] All = new short[speed.Length + item.Length];
            Array.Copy(speed, 0, All, 0, speed.Length);
            Array.Copy(item, 0, All, speed.Length, item.Length);

            short[] sourceArray;
            if (Item == 6)
            {
                sourceArray = speed;
            }
            else if (Item == 4)
            {
                sourceArray = item;
            }
            else
            {
                sourceArray = All;
            }

            // ============= 核心逻辑 =============
            Random random = new Random();

            // 1. 获取当前列表中已存在的非0数字（不能重复使用）
            HashSet<short> usedNumbers = new HashSet<short>(tunes.Where(x => x != 0));

            // 2. 从源数组中筛选出【可用的候选数字】：不在原列表中
            var availableNumbers = sourceArray.Where(num => !usedNumbers.Contains(num)).ToList();

            // 3. 找到所有需要填充的 0 的索引
            var zeroIndexes = tunes
                .Select((value, index) => new { value, index })
                .Where(x => x.value == 0)
                .Select(x => x.index)
                .ToList();

            // 4. 随机不重复填充每个 0 位置
            foreach (int index in zeroIndexes)
            {
                // 随机取一个可用数字
                int randomIndex = random.Next(availableNumbers.Count);
                short selectedNum = availableNumbers[randomIndex];

                // 填充
                tunes[index] = selectedNum;

                // 从候选池中移除，保证不重复
                availableNumbers.RemoveAt(randomIndex);
            }

            // 输出结果查看
            return tunes;
        }

        /// <summary>
        /// 从 kartPassQuestAutomation.xml 的全部 kartPassQuestInfo 中选出当前时间生效的赛季节点。
        /// 客户端包内通常同时带「当前赛季」和「下一赛季」两条记录，直接取第一个会拿到尚未开始的赛季，
        /// 导致 seasonPeriod 校验失败、卡丁车通行证任务一条都不下发。都不在时间段内时回退到第一个。
        /// </summary>
        public static XElement SelectActiveKartPassQuestInfo(IEnumerable<XElement> infos)
        {
            if (infos == null) return null;
            List<XElement> list = new List<XElement>();
            foreach (XElement info in infos)
            {
                if (info != null) list.Add(info);
            }
            if (list.Count == 0) return null;

            foreach (XElement info in list)
            {
                if (GetSeasonElapsedDay(info.Attribute("seasonPeriod")?.Value) != null)
                {
                    string activeSeasonId = info.Attribute("seasonId")?.Value;
                    Log.Info($"[Quest] 卡丁车通行证生效赛季 seasonId={activeSeasonId}");
                    return info;
                }
            }

            string fallbackSeasonId = list[0].Attribute("seasonId")?.Value;
            Log.Info($"[Quest] 卡丁车通行证赛季均不在时间段内，回退 seasonId={fallbackSeasonId}");
            return list[0];
        }

        /// <summary>
        /// 返回当前时间在 seasonPeriod 内已过去的天数（赛季首日 = 0），不在时间段内返回 null。
        /// 通行证任务按周刷新，用天数 / 7 定位当前是赛季第几周（0 起）。
        /// </summary>
        private static int? GetSeasonElapsedDay(string period)
        {
            try
            {
                var times = period.Split('~');
                string startStr = times[0];
                string endStr = times[1];

                DateTime startTime = DateTime.Parse(startStr);
                DateTime endTime = DateTime.Parse(endStr);
                DateTime now = DateTime.Now;

                if (now < startTime || now > endTime)
                    return null;

                return (now.Date - startTime.Date).Days;
            }
            catch
            {
                return null;
            }
        }
    }
}
