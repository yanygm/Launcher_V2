using System;
using System.Collections.Generic;
using System.IO;
using KartRider;

namespace Profile;

internal static class PlayerIdentity
{
    // 旧版本从 1 起按登录顺序发临时号；固定号另起号段。
    private const uint FirstUserNo = 1_000_000;
    private const string CounterFile = "NextUserNo.json";
    private static readonly object Gate = new();
    private static readonly Dictionary<string, uint> ByName = new(StringComparer.Ordinal);
    private static readonly Dictionary<uint, string> ById = new();
    private static string _loadedRoot;
    private static uint _next;

    private sealed record UserNoData(uint UserNo);

    internal static bool IsPersistent(uint userNo) => userNo is >= FirstUserNo and <= int.MaxValue;

    internal static uint Find(string nickname)
    {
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

    internal static uint GetOrCreate(string nickname)
    {
        if (!ClientSession.IsSafeNickname(nickname))
            throw new ArgumentException("无效的玩家昵称", nameof(nickname));

        lock (Gate)
        {
            Load();
            if (ByName.TryGetValue(nickname, out uint userNo))
            {
                ProfileService.EnsureUserNo(nickname, userNo);
                return userNo;
            }

            var profile = FileName.Load(nickname);
            // Windows 对路径末尾的点/空格等可能按已有目录解析，不能覆盖它的 ID。
            if (ReadProfileNumber(profile.NicknameDir) != null)
                throw new IOException($"玩家目录已分配 ID：{nickname}");

            if (_next >= int.MaxValue) throw new InvalidOperationException("玩家 ID 已用完");
            userNo = _next;
            WriteNumber(Path.Combine(_loadedRoot, CounterFile), ++_next);
            ProfileService.EnsureUserNo(nickname, userNo);
            ByName.Add(nickname, userNo);
            ById.Add(userNo, nickname);
            return userNo;
        }
    }

    internal static void MoveProfile(string oldName, string newName, string oldPath, string newPath)
    {
        lock (Gate)
        {
            uint userNo = GetOrCreate(oldName);
            if (ByName.ContainsKey(newName)) throw new IOException($"目标昵称已分配 ID：{newName}");
            Directory.Move(oldPath, newPath);
            ByName.Remove(oldName);
            ByName.Add(newName, userNo);
            ById[userNo] = newName;
        }
    }

    private static void Load()
    {
        string root = FileName.ProfileDir;
        if (_loadedRoot == root) return;

        ByName.Clear();
        ById.Clear();
        _next = FirstUserNo;
        if (Directory.Exists(root))
        {
            string counter = Path.Combine(root, CounterFile);
            if (File.Exists(counter))
            {
                _next = JsonHelper.DeserializeNoBom<UserNoData>(counter)?.UserNo ?? 0;
                if (!IsPersistent(_next)) throw new IOException($"玩家 ID 文件无效：{counter}");
            }
            foreach (string dir in Directory.EnumerateDirectories(root))
            {
                if (ReadProfileNumber(dir) is not uint userNo) continue;
                string nickname = Path.GetFileName(dir);
                if (!ById.TryAdd(userNo, nickname)) throw new IOException($"重复的玩家 ID：{userNo}");
                ByName.Add(nickname, userNo);
                _next = Math.Max(_next, userNo + 1);
            }
        }
        _loadedRoot = root;
    }

    private static uint? ReadProfileNumber(string directory)
    {
        string path = Path.Combine(directory, "Launcher.json");
        uint userNo = JsonHelper.DeserializeNoBom<UserNoData>(path)?.UserNo ?? 0;
        if (IsPersistent(userNo)) return userNo;
        if (userNo != 0) throw new IOException($"玩家 ID 文件无效：{path}");
        return null;
    }

    private static void WriteNumber(string path, uint userNo) =>
        JsonHelper.WriteAllTextAtomic(path, JsonHelper.Serialize(new UserNoData(userNo)), allowCopyFallback: false);
}
