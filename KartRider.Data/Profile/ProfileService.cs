using KartRider;
using KartRider.Logging;
using RiderData;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;

namespace Profile
{
    /// <summary>
    /// 玩家档案服务。
    ///
    /// 原实现每次 GetProfileConfig 都会：读整个文件 → 两次编码探测 → 一次 JsonDocument 校验 →
    /// 一次反序列化，并且失败时静默返回默认档案（随后任意 Save 会把真实存档覆盖成空白）。
    ///
    /// 现在：进程内缓存 + 写时比较（内容未变不落盘）+ 原子替换 + 失败保留上次好数据。
    /// </summary>
    public class ProfileService
    {
        private sealed class Entry
        {
            public ProfileConfig Config;
            public string LastJson;
            public bool LoadedFromDisk;
        }

        private static readonly ConcurrentDictionary<string, Entry> Cache =
            new ConcurrentDictionary<string, Entry>(StringComparer.Ordinal);

        private static readonly object SettingsLock = new object();

        public static Setting SettingConfig { get; set; } = new Setting();

        public static int CachedProfiles => Cache.Count;

        public static ProfileConfig GetProfileConfig(string Nickname)
        {
            Nickname = PlayerIdentity.ResolveNickname(Nickname);
            if (string.IsNullOrEmpty(Nickname))
            {
                return new ProfileConfig();
            }

            if (Cache.TryGetValue(Nickname, out Entry cached))
            {
                Metrics.Inc(ref Metrics.ProfileCacheHits);
                return cached.Config;
            }

            Entry entry = Cache.GetOrAdd(Nickname, key => LoadEntry(key));
            return entry.Config;
        }

        private static Entry LoadEntry(string nickname)
        {
            Metrics.Inc(ref Metrics.ProfileCacheMisses);
            var entry = new Entry
            {
                Config = new ProfileConfig(),
                LastJson = null,
                LoadedFromDisk = false
            };

            try
            {
                fileName file = FileName.Load(nickname);
                if (file == null)
                {
                    return entry;
                }
                if (File.Exists(file.config_path))
                {
                    Metrics.Inc(ref Metrics.ProfileDiskReads);
                    ProfileConfig loaded = JsonHelper.DeserializeNoBom<ProfileConfig>(file.config_path);
                    if (loaded != null)
                    {
                        entry.Config = loaded;
                        entry.LoadedFromDisk = true;
                        // 记住磁盘上的原始内容，后续 Save 可据此跳过无意义的写盘
                        entry.LastJson = JsonHelper.Serialize(loaded);
                    }
                }
                else
                {
                    // 首次登录：落一份默认档案（原子写入）
                    string json = JsonHelper.Serialize(entry.Config);
                    JsonHelper.WriteAllTextAtomic(file.config_path, json);
                    entry.LastJson = json;
                    entry.LoadedFromDisk = true;
                }
            }
            catch (Exception ex)
            {
                Log.Error($"[Profile] 读取档案失败 {nickname}，使用默认值（不落盘，避免覆盖真实数据）: {ex.Message}", ex);
                entry.LoadedFromDisk = false;
                entry.LastJson = null;
            }

            return entry;
        }

        public static void SaveSettings()
        {
            lock (SettingsLock)
            {
                try
                {
                    string json = JsonHelper.Serialize(SettingConfig);

                    // 内容没变就不写：避免每次启动都 File.Replace 一次，把用户手改的配置挤成 .bak
                    try
                    {
                        if (File.Exists(FileName.Load_Settings))
                        {
                            string existing = JsonHelper.ReadAllTextDetect(FileName.Load_Settings);
                            if (string.Equals(existing, json, StringComparison.Ordinal))
                            {
                                return;
                            }
                        }
                    }
                    catch
                    {
                        // 读不出来就照常写
                    }

                    JsonHelper.WriteAllTextAtomic(FileName.Load_Settings, json);
                }
                catch (Exception ex)
                {
                    Log.Error("[Profile] 保存设置失败", ex);
                }
            }
        }

        public static void LoadSettings()
        {
            if (File.Exists(FileName.Load_Settings))
            {
                SettingConfig = JsonHelper.DeserializeNoBom<Setting>(FileName.Load_Settings) ?? new Setting();
                SaveSettings();
            }
        }

        public static void Save(string Nickname, ProfileConfig config)
        {
            TrySave(Nickname, config);
        }

        internal static bool TrySave(string Nickname, ProfileConfig config)
        {
            Nickname = PlayerIdentity.ResolveNickname(Nickname);
            if (string.IsNullOrEmpty(Nickname) || config == null)
            {
                return false;
            }

            fileName file = FileName.Load(Nickname);
            if (file == null)
            {
                return false;
            }

            Entry entry = Cache.GetOrAdd(Nickname, LoadEntry);
            lock (entry)
            {
                if (entry.Config.UserNo != 0) config.UserNo = entry.Config.UserNo;
                entry.Config = config;
                return SaveEntry(Nickname, file, entry, allowCopyFallback: true);
            }
        }

        private static bool SaveEntry(string nickname, fileName file, Entry entry, bool allowCopyFallback)
        {
            if (!entry.LoadedFromDisk)
            {
                // 档案从未成功读到过真实数据：拒绝写盘，避免把玩家存档洗成默认值
                Log.Warn($"[Profile] 拒绝保存 {nickname}：当前档案未从磁盘成功加载（保护数据）");
                return false;
            }

            try
            {
                string json = JsonHelper.Serialize(entry.Config);
                if (entry.LastJson != null && string.Equals(entry.LastJson, json, StringComparison.Ordinal) && File.Exists(file.config_path))
                {
                    return true; // 内容未变化，跳过写盘
                }
                Metrics.Inc(ref Metrics.ProfileDiskWrites);
                JsonHelper.WriteAllTextAtomic(file.config_path, json, allowCopyFallback);
                entry.LastJson = json;
                return true;
            }
            catch (Exception ex)
            {
                Log.Error($"[Profile] 保存档案失败 {nickname}", ex);
                return false;
            }
        }

        internal static void EnsureUserNo(string nickname, uint userNo, bool replaceExisting = false)
        {
            nickname = PlayerIdentity.ResolveNickname(nickname);
            Entry entry = Cache.GetOrAdd(nickname, LoadEntry);
            lock (entry)
            {
                if (entry.Config.UserNo == userNo) return;
                uint previous = entry.Config.UserNo;
                if (!replaceExisting && !PlayerIdentity.IsLegacyRecord(previous))
                    throw new IOException($"玩家档案已有其他 ID：{nickname}");

                entry.Config.UserNo = userNo;
                if (SaveEntry(nickname, FileName.Load(nickname), entry, allowCopyFallback: false)) return;
                entry.Config.UserNo = previous;
                throw new IOException($"无法保存玩家 ID：{nickname}");
            }
        }

        public static void Load(string Nickname)
        {
            Nickname = PlayerIdentity.ResolveNickname(Nickname);
            if (string.IsNullOrEmpty(Nickname))
            {
                return;
            }
            GetProfileConfig(Nickname);
        }

        /// <summary>改名后迁移缓存键，避免旧昵称档案占用内存。</summary>
        public static void OnNicknameChanged(string oldNickname, string newNickname)
        {
            if (string.IsNullOrEmpty(oldNickname) || string.IsNullOrEmpty(newNickname) || oldNickname == newNickname)
            {
                return;
            }
            if (Cache.TryRemove(oldNickname, out Entry entry))
            {
                Cache[newNickname] = entry;
            }
        }

        public static void Forget(string Nickname)
        {
            if (!string.IsNullOrEmpty(Nickname))
            {
                Cache.TryRemove(Nickname, out _);
            }
        }
    }
}
