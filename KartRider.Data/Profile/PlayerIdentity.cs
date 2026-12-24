using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KartRider;
using KartRider.Logging;

namespace Profile;

internal static class PlayerIdentity
{
    // 旧版本从 1 起按登录顺序发临时号；固定号另起号段。
    private const uint FirstUserNo = 1_000_000;
    private const string CounterFile = "NextUserNo.json";
    private static readonly object Gate = new();
    private static readonly Dictionary<string, uint> ByName = new(StringComparer.Ordinal);
    private static readonly Dictionary<uint, string> ById = new();
    // 改名后旧昵称 → 新昵称。改名后的残留引用（缓存、延迟保存等）继续指向新档案，
    // 不会在旧昵称下重新创建目录或 Launcher.json；旧昵称再次登录时清除该映射作为新玩家。
    private static readonly Dictionary<string, string> RenamedTo = new(StringComparer.Ordinal);
    // 重复 ID 且暂时无法自动重新分配的昵称；下次登录时再分配新 ID。
    private static readonly HashSet<string> DuplicateNames = new(StringComparer.Ordinal);
    private static string _loadedRoot;
    private static uint _next;

    private sealed record UserNoData(uint UserNo);
    private sealed record CounterData(uint UserNo, uint PreviousNext);

    internal static bool IsPersistent(uint userNo) => userNo is >= FirstUserNo and <= int.MaxValue;

    // 本版仅为旧本地存档保留昵称匹配；下版移除。
    internal static bool IsLegacyRecord(uint userNo) => userNo < FirstUserNo;

    /// <summary>把改名前的旧昵称解析到当前昵称（没有改名记录则原样返回）。</summary>
    internal static string ResolveNickname(string nickname)
    {
        if (string.IsNullOrEmpty(nickname)) return nickname;
        lock (Gate)
        {
            string current = nickname;
            for (int i = 0; i < 16 && RenamedTo.TryGetValue(current, out string next) && next != current; i++)
            {
                current = next;
            }
            return current;
        }
    }

    /// <summary>昵称被重新登录使用时，清除它作为“旧昵称”的重定向。</summary>
    internal static void ClearRenamedAlias(string nickname)
    {
        if (string.IsNullOrEmpty(nickname)) return;
        lock (Gate)
        {
            if (!RenamedTo.Remove(nickname)) return;
            // 重新使用旧昵称时清掉别名缓存，让它按新玩家重新建目录/新档案。
            FileName.Forget(nickname);
            ProfileService.Forget(nickname);
        }
    }

    internal static uint Find(string nickname)
    {
        if (string.IsNullOrEmpty(nickname)) return 0;
        lock (Gate)
        {
            Load();
            if (ByName.TryGetValue(nickname, out uint userNo)) return userNo;
            string resolved = ResolveNickname(nickname);
            return ByName.GetValueOrDefault(resolved);
        }
    }

    // 面向客户端输入：只匹配现在的昵称，不把改名前的历史别名当成目标账号。
    internal static uint FindCurrent(string nickname)
    {
        if (string.IsNullOrEmpty(nickname)) return 0;
        lock (Gate)
        {
            Load();
            return ByName.GetValueOrDefault(nickname);
        }
    }

    internal static string FindName(uint userNo)
    {
        lock (Gate)
        {
            Load();
            return ById.GetValueOrDefault(userNo);
        }
    }

    internal static KeyValuePair<uint, string>[] GetPlayers()
    {
        lock (Gate)
        {
            Load();
            return ById.ToArray();
        }
    }

    internal static uint GetOrCreate(string nickname)
    {
        if (!ClientSession.IsSafeNickname(nickname))
            throw new ArgumentException("无效的玩家昵称", nameof(nickname));

        lock (QuestProgress.ProgressLock)
        lock (Gate)
        {
            Load();
            if (ByName.TryGetValue(nickname, out uint userNo))
            {
                ProfileService.EnsureUserNo(nickname, userNo);
                return userNo;
            }
            if (RenamedTo.ContainsKey(nickname))
            {
                // 改名后的残留引用仍属于改名后的玩家；只有登录入口会先清除别名。
                string current = ResolveNickname(nickname);
                if (ByName.TryGetValue(current, out uint redirected))
                {
                    ProfileService.EnsureUserNo(current, redirected);
                    return redirected;
                }
            }

            bool duplicate = DuplicateNames.Contains(nickname);
            var profile = FileName.Load(nickname);
            // Windows 对路径末尾的点/空格等可能按已有目录解析，不能覆盖它的 ID。
            if (!duplicate && ReadProfileNumber(profile.NicknameDir) != null)
                throw new IOException($"玩家目录已分配 ID：{nickname}");

            if (_next >= int.MaxValue) throw new InvalidOperationException("玩家 ID 已用完");
            userNo = _next;
            WriteNumber(Path.Combine(_loadedRoot, CounterFile), ++_next);
            ProfileService.EnsureUserNo(nickname, userNo, replaceExisting: duplicate);
            DuplicateNames.Remove(nickname);
            ByName.Add(nickname, userNo);
            ById.Add(userNo, nickname);
            return userNo;
        }
    }

    internal static uint GetLegacyAccountPlayer(string nickname)
    {
        if (!ClientSession.IsSafeNickname(nickname)) return 0;
        lock (QuestProgress.ProgressLock)
        lock (Gate)
        {
            Load();
            if (ByName.TryGetValue(nickname, out uint id)) return id;
            if (RenamedTo.ContainsKey(nickname) || DuplicateNames.Contains(nickname)
                || !File.Exists(Path.Combine(_loadedRoot, nickname, "Launcher.json"))
                || !Directory.EnumerateDirectories(_loadedRoot).Any(path => Path.GetFileName(path) == nickname))
                return 0;
            return GetOrCreate(nickname);
        }
    }

    internal static uint CreateAccountPlayer(string nickname, Func<uint, bool> bindAccount)
    {
        if (!ClientSession.IsSafeNickname(nickname)) return 0;
        lock (QuestProgress.ProgressLock)
        lock (Gate)
        {
            Load();
            string path = Path.Combine(_loadedRoot, nickname);
            if (ByName.ContainsKey(nickname) || RenamedTo.ContainsKey(nickname) || Directory.Exists(path)) return 0;

            uint id = GetOrCreate(nickname);
            bool bound = false;
            try
            {
                bound = bindAccount(id);
                return bound ? id : 0;
            }
            finally
            {
                if (!bound)
                {
                    // 此目录由本次创建。分配计数器不回退，避免重用固定 ID。
                    Directory.Delete(path, recursive: true);
                    ByName.Remove(nickname);
                    ById.Remove(id);
                    FileName.Forget(nickname);
                    ProfileService.Forget(nickname);
                }
            }
        }
    }

    internal static void MoveProfile(uint userNo, string oldName, string newName, string oldPath, string newPath)
    {
        lock (Gate)
        {
            if (userNo == 0 || FindCurrent(oldName) != userNo)
                throw new IOException($"改名前的账号身份已变化：{oldName}");
            if (ByName.ContainsKey(newName)) throw new IOException($"目标昵称已分配 ID：{newName}");
            if (!File.Exists(Path.Combine(oldPath, "Launcher.json")))
                throw new IOException($"改名前缺少玩家档案：{oldName}");

            Directory.Move(oldPath, newPath);
            try
            {
                if (ServiceRegistry.GetService("AccountNicknameSync") is Func<uint, string, string, bool> sync
                    && !sync(userNo, oldName, newName))
                    throw new IOException($"账号昵称无法同步：{oldName} → {newName}");
            }
            catch (Exception ex)
            {
                Directory.Move(newPath, oldPath);
                throw new IOException($"账号昵称同步失败：{oldName} → {newName}", ex);
            }

            if (Directory.Exists(oldPath))
            {
                // 兜底：改名后旧档案目录必须消失，避免下次扫描又把旧昵称当成独立玩家。
                try
                {
                    Directory.Delete(oldPath, true);
                    Log.Warn($"[Rename] 已清理旧档案目录残留: {oldPath}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Error($"[Rename] 旧档案目录未能删除: {oldPath}", ex);
                }
            }
            ByName.Remove(oldName);
            ByName.Add(newName, userNo);
            ById[userNo] = newName;
            DuplicateNames.Remove(oldName);
            DuplicateNames.Remove(newName);

            // 旧名 → 新名；同时修正指向旧名的旧别名链，避免新名自身仍被旧映射覆盖。
            RenamedTo.Remove(newName);
            foreach (string key in RenamedTo.Where(pair => pair.Value == oldName).Select(pair => pair.Key).ToArray())
            {
                RenamedTo[key] = newName;
            }
            RenamedTo[oldName] = newName;
        }
    }

    private static void Load()
    {
        string root = FileName.ProfileDir;
        if (_loadedRoot == root) return;

        ByName.Clear();
        ById.Clear();
        RenamedTo.Clear();
        DuplicateNames.Clear();
        _next = FirstUserNo;
        if (Directory.Exists(root))
        {
            string counter = Path.Combine(root, CounterFile);
            if (File.Exists(counter))
            {
                var stored = JsonHelper.DeserializeNoBom<CounterData>(counter);
                if (stored == null || stored.UserNo is 0 or > int.MaxValue || stored.PreviousNext > int.MaxValue)
                    throw new IOException($"玩家 ID 文件无效：{counter}");
                _next = Math.Max(FirstUserNo, Math.Max(stored.UserNo, stored.PreviousNext));
            }

            var entries = new List<(string Nickname, uint UserNo, DateTime Created)>();
            foreach (string dir in Directory.EnumerateDirectories(root))
            {
                if (ReadProfileNumber(dir) is not uint userNo) continue;
                entries.Add((Path.GetFileName(dir), userNo, Directory.GetCreationTimeUtc(dir)));
                _next = Math.Max(_next, userNo + 1);
            }

            // 正常情况 ID 唯一。出现重复通常是复制了玩家目录 / 同时开了两个启动器抢到同一个号，
            // 或者改名后旧昵称目录被重新创建（创建时间反而晚于新昵称目录）：
            // 保留创建时间最早的目录的原 ID；其余目录立即分配新 ID，并同步递增
            // NextUserNo.json，确保后续新玩家不会再拿到同一个号。
            foreach (var group in entries.GroupBy(e => e.UserNo))
            {
                var ordered = group
                    .OrderBy(e => e.Created)
                    .ThenBy(e => e.Nickname, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                (string Nickname, uint UserNo, DateTime Created) keep = ordered[0];
                ById[keep.UserNo] = keep.Nickname;
                ByName[keep.Nickname] = keep.UserNo;
                foreach (var dup in ordered.Skip(1))
                {
                    uint oldNo = dup.UserNo;
                    try
                    {
                        if (_next >= int.MaxValue) throw new InvalidOperationException("玩家 ID 已用完");
                        uint newNo = _next;
                        WriteNumber(counter, newNo + 1);
                        _next = newNo + 1;
                        ProfileService.EnsureUserNo(dup.Nickname, newNo, replaceExisting: true);
                        ByName[dup.Nickname] = newNo;
                        ById[newNo] = dup.Nickname;
                        Log.Error($"[PlayerIdentity] 重复的玩家 ID {oldNo}：保留最早创建 {keep.Nickname}，{dup.Nickname} 已重新分配 ID {newNo}（NextUserNo={_next}）");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        DuplicateNames.Add(dup.Nickname);
                        Log.Error($"[PlayerIdentity] 重复的玩家 ID {oldNo}：保留最早创建 {keep.Nickname}，{dup.Nickname} 暂时无法重新分配（下次登录再试）: {ex.Message}");
                    }
                }
            }
        }
        _loadedRoot = root;
    }

    private static uint? ReadProfileNumber(string directory)
    {
        string path = Path.Combine(directory, "Launcher.json");
        uint userNo = JsonHelper.DeserializeNoBom<UserNoData>(path)?.UserNo ?? 0;
        if (IsPersistent(userNo)) return userNo;
        if (!IsLegacyRecord(userNo)) throw new IOException($"玩家 ID 文件无效：{path}");
        return null;
    }

    private static void WriteNumber(string path, uint userNo) =>
        JsonHelper.WriteAllTextAtomic(path, JsonHelper.Serialize(new UserNoData(userNo)), allowCopyFallback: false);
}
