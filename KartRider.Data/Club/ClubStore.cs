using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using KartRider.Logging;
using Profile;

namespace KartRider
{
    /// <summary>俱乐部成员（对应 PrGetClubRealCrewListPacket 的单条记录）。</summary>
    public class ClubMember
    {
        public uint UserNo { get; set; }
        internal uint FixedUserNo => PlayerIdentity.IsPersistent(UserNo) ? UserNo : 0;
        public string Nickname { get; set; } = "";
        // RP 不落盘：玩家 RP 是实时属性，发包时从 ProfileService 读取真实资料，
        // 这里若存快照会随玩家打比赛/升级而过期。
        public int Grade { get; set; } = 2;
        public uint WeeklyActivity { get; set; }
        public uint TotalActivity { get; set; }
        /// <summary>加入俱乐部时间。官服成员记录里是 WriteDateTime 编码的加入日期，
        /// 必须落盘保存真实时间，否则客户端显示 1900-01-01。</summary>
        public DateTime JoinDate { get; set; }
        public DateTime GradeChangedAt { get; set; }
        public uint Donated { get; set; }
    }

    public class ClubDonation
    {
        public uint UserNo { get; set; }
        public string Nickname { get; set; } = "";
        public DateTime Date { get; set; }
    }

    /// <summary>一个俱乐部的完整持久化数据。多个玩家可各自创建独立俱乐部。</summary>
    public class ClubInfo
    {
        public uint Id { get; set; }
        public string Name { get; set; } = "";
        public string Intro { get; set; } = "";
        public int Logo { get; set; }
        public int Line { get; set; }
        public DateTime CreatedAt { get; set; }
        public int Level { get; set; } = 1;
        public int? RiderCenterLevel { get; set; }
        public int MaxMembers { get; set; } = 100;
        /// <summary>目录和会馆使用的活跃度上限。读旧存档时保留原配置。</summary>
        public uint MaxActivity { get; set; } = 1000000;
        public uint Activity { get; set; }
        public uint WeeklyActivity { get; set; }
        public DateOnly? ActivityWeek { get; set; }
        public long DisplayRevision { get; set; }
        public long WaitingRevision { get; set; }
        public uint Bank { get; set; }
        public byte AutoJoin { get; set; }
        public string AutoJoinChangedBy { get; set; } = "";
        public DateTime? AutoJoinChangedAtUtc { get; set; }
        /// <summary>会长昵称；成员列表里的 5 号职位始终与此保持一致。</summary>
        public string Leader { get; set; } = "";
        public List<ClubMember> Members { get; set; } = new List<ClubMember>();
        public List<ClubMember> Waiting { get; set; } = new List<ClubMember>();
        public List<ClubDonation> Donations { get; set; } = new List<ClubDonation>();
        public uint SpeedWins { get; set; }
        public uint SpeedLosses { get; set; }
        public uint ItemWins { get; set; }
        public uint ItemLosses { get; set; }
    }

    public class ClubStoreData
    {
        public uint NextId { get; set; } = 10000;
        public List<ClubInfo> Clubs { get; set; } = new List<ClubInfo>();
    }

    public enum ClubJoinResult
    {
        Ok = 0,
        NotFound = 1,
        AlreadyMember = 2,
        AlreadyApplied = 3,
        Full = 4,
        WaitingFull = 5,
        LeaveCooldown = 6,
    }

    internal enum ClubEditResult
    {
        Ok = 0,
        Unavailable = 1,
        ClubChanged = 3,
        InsufficientBudget = 14,
        DuplicateName = 19,
    }

    internal enum ClubCreateResult
    {
        Ok = 0,
        DuplicateName = 1,
        Unavailable = 2,
        AlreadyMember = 6,
    }

    /// <summary>
    /// 多俱乐部存储：每个俱乐部独立一个文件 Club\{俱乐部Id}_{俱乐部名}.json。
    /// 与 ModelMax / Exceed 一样按文件时间戳缓存，外部改文件后下次读取自动生效；
    /// 所有变更立即写回对应俱乐部文件，保证创建/加入/审批/踢人/退出/解散跨会话保留。
    /// 一个玩家同一时间只能属于一个俱乐部；不同玩家创建的俱乐部各自独立保存。
    /// 唯一真相是 ClubStore：是否入会一律以本存储为准；ProfileConfig 里的俱乐部字段
    /// 只作为记录/展示缓存，由 SyncProfile/ClearProfile 在每次成员或资料变更时同步维护，
    /// 任何判定逻辑都不得反过来读它。
    /// </summary>
    public static class ClubStore
    {
        internal static readonly object Gate = new object();
        internal const uint CreateCost = 100000;
        internal const int MaximumLevel = 5;
        internal const int WaitingCapacity = 50;
        // 俱乐部预算扣款的单位为万金币；显示和实际扣款共用该值。
        internal const uint RenameCost = 10;
        internal const uint MarkChangeCost = 10;
        internal const int UpgradeRequiredMembers = 1;
        private const uint DonationLucciPerUnit = 10000;
        private static ClubStoreData _data;
        private static string _snapshot = "";
        private static Timer _weeklyActivityTimer;
        /// <summary>俱乐部 Id → 当前实际文件路径，改名/解散时用来定位并删除旧文件。</summary>
        private static readonly Dictionary<uint, string> _paths = new Dictionary<uint, string>();

        private static ClubStoreData Data
        {
            get
            {
                lock (Gate)
                {
                    RefreshIfNeeded(GetActivityWeek(DateTimeOffset.UtcNow));
                    return _data;
                }
            }
        }

        /// <summary>目录指纹：文件名 + 最后写入时间，任一俱乐部文件变化都会触发重载。</summary>
        private static string DirectorySignature()
        {
            try
            {
                if (!Directory.Exists(FileName.ClubDir)) return "";
                string[] files = Directory.GetFiles(FileName.ClubDir, "*.json");
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                var sb = new System.Text.StringBuilder();
                foreach (string file in files)
                {
                    string name = Path.GetFileName(file);
                    if (!HasIdPrefix(name)) continue;
                    sb.Append(name).Append('|').Append(File.GetLastWriteTimeUtc(file).Ticks).Append(';');
                }
                return sb.ToString();
            }
            catch
            {
                return "";
            }
        }

        private static bool HasIdPrefix(string fileName)
        {
            int sep = fileName.IndexOf('_');
            return sep > 0 && uint.TryParse(fileName.Substring(0, sep), out _);
        }

        private static void RefreshIfNeeded(DateOnly week)
        {
            string signature = DirectorySignature();
            if (_data == null || signature != _snapshot)
            {
                _data = Load(out var migrated);
                _snapshot = DirectorySignature();
                foreach (ClubInfo club in _data.Clubs)
                    if (migrated.Contains(club.Id)) Save(club, invalidateOnFailure: false);
            }
            foreach (ClubInfo club in _data.Clubs)
            {
                if (club.ActivityWeek >= week) continue;

                DateOnly? previous = club.ActivityWeek;
                club.ActivityWeek = week;
                club.WeeklyActivity = 0;
                foreach (ClubMember member in club.Members) member.WeeklyActivity = 0;
                if (!Save(club, invalidateOnFailure: false))
                {
                    // 本周读到的值仍应为零；保留旧周标记，下次有机会再写盘。
                    club.ActivityWeek = previous;
                }
            }
        }

        internal static DateOnly GetActivityWeek(DateTimeOffset now)
        {
            DateOnly date = DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromHours(8)).Date);
            int daysSinceMonday = ((int)date.DayOfWeek + 6) % 7;
            return date.AddDays(-daysSinceMonday);
        }

        internal static void StartWeeklyActivityReset()
        {
            lock (Gate)
            {
                _weeklyActivityTimer ??= new Timer(_ =>
                {
                    lock (Gate)
                    {
                        if (_weeklyActivityTimer != null)
                            RefreshIfNeeded(GetActivityWeek(DateTimeOffset.UtcNow));
                    }
                }, null, TimeSpan.Zero, TimeSpan.FromMinutes(1));
            }
        }

        internal static void StopWeeklyActivityReset()
        {
            lock (Gate)
            {
                _weeklyActivityTimer?.Dispose();
                _weeklyActivityTimer = null;
            }
        }

        private static ClubStoreData Load(out HashSet<uint> migrated)
        {
            var data = new ClubStoreData();
            migrated = new HashSet<uint>();
            var fileVersions = new Dictionary<uint, (long Revision, DateTime WrittenAt)>();
            _paths.Clear();
            try
            {
                string dir = FileName.ClubDir;
                if (!Directory.Exists(dir)) return data;

                string[] files = Directory.GetFiles(dir, "*.json");
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                foreach (string file in files)
                {
                    string name = Path.GetFileName(file);
                    int sep = name.IndexOf('_');
                    if (sep <= 0 || !uint.TryParse(name.Substring(0, sep), out uint fileId)) continue;
                    if (fileId == 0) continue;
                    ClubInfo club;
                    try
                    {
                        club = JsonHelper.DeserializeNoBom<ClubInfo>(file);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"[ClubStore] 跳过无法读取的俱乐部文件 {file}: {ex.Message}");
                        continue;
                    }
                    if (club == null) continue;
                    DateTime writtenAt = File.GetLastWriteTimeUtc(file);
                    bool hasPrevious = fileVersions.TryGetValue(fileId, out var previous);
                    if (hasPrevious)
                    {
                        // 复制或恢复旧副本会改变文件时间；同 ID 优先使用最后保存的资料版本。
                        if (club.DisplayRevision < previous.Revision ||
                            club.DisplayRevision == previous.Revision && writtenAt <= previous.WrittenAt)
                            continue;
                    }
                    club.Id = fileId;
                    club.Members ??= new List<ClubMember>();
                    club.Waiting ??= new List<ClubMember>();
                    club.Donations ??= new List<ClubDonation>();
                    club.Members.RemoveAll(m => m == null || string.IsNullOrEmpty(m.Nickname));
                    club.Waiting.RemoveAll(m => m == null || string.IsNullOrEmpty(m.Nickname));
                    club.Donations.RemoveAll(d => d == null);
                    bool migratedId = false;
                    foreach (ClubMember member in club.Members.Concat(club.Waiting))
                    {
                        if (member.FixedUserNo != 0)
                        {
                            member.Nickname = PlayerIdentity.FindName(member.UserNo) ?? member.Nickname;
                        }
                        else if (ClientSession.IsSafeNickname(member.Nickname)
                            && File.Exists(Path.Combine(FileName.ProfileDir, member.Nickname, "Launcher.json")))
                        {
                            // 旧号仅是会话序号。只按已有档案的昵称迁移，不能凭旧号认领成员。
                            try
                            {
                                member.UserNo = PlayerIdentity.GetOrCreate(member.Nickname);
                                member.Nickname = PlayerIdentity.FindName(member.UserNo) ?? member.Nickname;
                                migratedId = true;
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                Log.Warn($"[ClubStore] 暂不能为 {member.Nickname} 迁移固定 ID：{ex.Message}");
                            }
                        }
                    }
                    foreach (ClubDonation donation in club.Donations)
                    {
                        if (!PlayerIdentity.IsLegacyRecord(donation.UserNo) || string.IsNullOrEmpty(donation.Nickname)) continue;
                        uint userNo = PlayerIdentity.Find(donation.Nickname);
                        if (!PlayerIdentity.IsPersistent(userNo)) continue;
                        donation.UserNo = userNo;
                        migratedId = true;
                    }
                    if (string.IsNullOrEmpty(club.Name)) club.Name = "club";
                    var leader = club.Members.Find(m => m.Grade == 5)
                        ?? club.Members.Find(m => SameName(m.Nickname, club.Leader))
                        ?? club.Members.FirstOrDefault();
                    if (leader != null)
                    {
                        club.Leader = leader.Nickname;
                        foreach (var member in club.Members)
                            member.Grade = member == leader ? 5 : Math.Clamp(member.Grade, 2, 4);
                        if (club.CreatedAt == default) club.CreatedAt = leader.JoinDate;
                    }
                    if (club.CreatedAt == default) club.CreatedAt = File.GetCreationTime(file);
                    // 旧存档没有周标记，以最后写入所属周保留当周数据，跨周再清零。
                    club.ActivityWeek ??= GetActivityWeek(writtenAt);
                    fileVersions[fileId] = (club.DisplayRevision, writtenAt);
                    if (club.DisplayRevision == 0) club.DisplayRevision = writtenAt.Ticks;
                    if (club.WaitingRevision == 0) club.WaitingRevision = club.DisplayRevision;
                    if (hasPrevious) data.Clubs.RemoveAll(c => c.Id == fileId);
                    if (migratedId) migrated.Add(fileId);
                    else migrated.Remove(fileId);
                    data.Clubs.Add(club);
                    _paths[fileId] = file;
                    if (fileId >= data.NextId && fileId < uint.MaxValue) data.NextId = fileId + 1;
                }
            }
            catch (Exception ex)
            {
                Log.Error($"[ClubStore] 读取失败，使用空数据: {ex.Message}");
            }
            return data;
        }

        private static bool SameName(string left, string right) =>
            string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

        private static bool Save(ClubInfo club, bool invalidateOnFailure = true, bool waitingChanged = false,
            bool renameFile = false)
        {
            long previousRevision = club.DisplayRevision;
            long previousWaitingRevision = club.WaitingRevision;
            try
            {
                Directory.CreateDirectory(FileName.ClubDir);
                _paths.TryGetValue(club.Id, out string existing);
                string path = renameFile || existing == null ? FileName.GetClubFile(club.Id, club.Name) : existing;
                bool pathChanged = existing != null && !string.Equals(path, existing, StringComparison.OrdinalIgnoreCase);
                if (!pathChanged && existing != null) path = existing;
                // 俱乐部资料与成员列表同档保存；客户端用 64 位标记是否变化来刷新两份缓存。
                club.DisplayRevision = Math.Max(DateTime.UtcNow.Ticks, previousRevision + 1);
                if (waitingChanged || club.WaitingRevision == 0)
                    club.WaitingRevision = club.DisplayRevision;
                JsonHelper.WriteAllTextAtomic(path, JsonHelper.Serialize(club), allowCopyFallback: false);
                _paths[club.Id] = path;
                if (pathChanged)
                {
                    // 先提交新档；即使清理失败，重载也会按同 ID 的资料版本读取新档。
                    try
                    {
                        File.Delete(existing);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Log.Warn($"[ClubStore] 俱乐部 {club.Id} 改名已保存，旧档清理失败：{ex.Message}");
                    }
                }
                _snapshot = DirectorySignature();
                return true;
            }
            catch (Exception ex)
            {
                club.DisplayRevision = previousRevision;
                club.WaitingRevision = previousWaitingRevision;
                Log.Error($"[ClubStore] 写入失败 {club.Id}: {ex.Message}");
                if (invalidateOnFailure) Invalidate();
                return false;
            }
        }

        private static bool Delete(ClubInfo club)
        {
            try
            {
                // 兼容旧版改名遗留的同 ID 文件，避免解散后旧副本重新出现。
                foreach (string path in Directory.GetFiles(FileName.ClubDir, $"{club.Id}_*.json"))
                    File.Delete(path);
                _paths.Remove(club.Id);
                _data.Clubs.Remove(club);
                _snapshot = DirectorySignature();
                return true;
            }
            catch (Exception ex)
            {
                Log.Error($"[ClubStore] 删除失败 {club.Id}: {ex.Message}");
                Invalidate();
                return false;
            }
        }

        public static void Invalidate()
        {
            lock (Gate)
            {
                _data = null;
                _snapshot = "";
                _paths.Clear();
            }
        }

        // ---------------------------------------------------------------- 查询

        /// <summary>按 ID 找俱乐部。</summary>
        public static ClubInfo Get(uint id)
        {
            lock (Gate)
            {
                return Data.Clubs.Find(club => club.Id == id);
            }
        }

        /// <summary>按昵称找玩家所在俱乐部（只看正式成员，不含申请中的）。</summary>
        public static ClubInfo GetByNickname(string nickname)
            => GetByPlayer(PlayerIdentity.FindCurrent(nickname), nickname);

        internal static ClubInfo GetByPlayer(uint userNo) => GetByPlayer(userNo, PlayerIdentity.FindName(userNo));

        private static ClubInfo GetByPlayer(uint userNo, string nickname)
        {
            if (string.IsNullOrEmpty(nickname)) return null;
            lock (Gate)
            {
                var clubs = Data.Clubs;
                return clubs.Find(club => club.Members.Exists(m => IsPlayer(m, nickname, userNo)));
            }
        }

        /// <summary>按昵称找玩家资料（跨俱乐部）。</summary>
        public static ClubMember FindMember(string nickname)
        {
            if (string.IsNullOrEmpty(nickname)) return null;
            lock (Gate)
            {
                return GetMember(GetByNickname(nickname), nickname);
            }
        }

        /// <summary>某个俱乐部里的成员。</summary>
        public static ClubMember GetMember(ClubInfo club, string nickname)
        {
            if (club == null || string.IsNullOrEmpty(nickname)) return null;
            uint userNo = PlayerIdentity.FindCurrent(nickname);
            return club.Members.Find(m => IsPlayer(m, nickname, userNo));
        }

        private static bool IsPlayer(ClubMember member, string nickname, uint userNo) =>
            PlayerIdentity.IsLegacyRecord(member.UserNo)
                ? SameName(member.Nickname, nickname)
                : userNo != 0 && member.FixedUserNo == userNo;

        // 改名之前先把固定 ID 写入涉及的俱乐部。即使在移动玩家目录之后中断，也能按 ID 恢复昵称。
        internal static bool PreparePlayerRename(uint userNo, string nickname)
        {
            lock (Gate)
            {
                foreach (ClubInfo club in Data.Clubs)
                {
                    var entries = club.Members.Concat(club.Waiting).Where(m => IsPlayer(m, nickname, userNo)).ToArray();
                    var donations = club.Donations.Where(d => PlayerIdentity.IsLegacyRecord(d.UserNo) && SameName(d.Nickname, nickname)).ToArray();
                    if (entries.Length == 0 && donations.Length == 0) continue;
                    foreach (var member in entries)
                    {
                        member.UserNo = userNo;
                    }
                    foreach (var donation in donations) donation.UserNo = userNo;
                    if (!Save(club)) return false;
                }
                return true;
            }
        }

        internal static void OnPlayerRenamed(uint userNo, string oldName, string newName)
        {
            lock (Gate)
            {
                foreach (ClubInfo club in Data.Clubs.ToArray())
                {
                    bool membersChanged = RenameIn(club.Members);
                    bool waitingChanged = RenameIn(club.Waiting);
                    if (!membersChanged && !waitingChanged) continue;

                    club.Leader = LeaderOf(club);
                    if (Save(club, invalidateOnFailure: false, waitingChanged: waitingChanged) && membersChanged)
                        SyncProfile(newName, club);
                }
            }

            bool RenameIn(List<ClubMember> members)
            {
                bool changed = false;
                foreach (ClubMember member in members)
                {
                    if (!IsPlayer(member, oldName, userNo)) continue;
                    member.Nickname = newName;
                    member.UserNo = userNo;
                    changed = true;
                }
                return changed;
            }
        }

        /// <summary>玩家待审批的俱乐部；每个玩家只允许有一条待审批申请。</summary>
        internal static ClubInfo GetPendingApplication(string nickname)
        {
            if (string.IsNullOrEmpty(nickname)) return null;
            lock (Gate)
            {
                var clubs = Data.Clubs;
                uint userNo = PlayerIdentity.Find(nickname);
                return clubs.Find(club => club.Waiting.Exists(member => IsPlayer(member, nickname, userNo)));
            }
        }

        internal static ClubMember GetApplicant(ClubInfo club, string nickname)
        {
            if (club == null || string.IsNullOrEmpty(nickname)) return null;
            uint userNo = PlayerIdentity.Find(nickname);
            return club.Waiting.Find(member => IsPlayer(member, nickname, userNo));
        }

        /// <summary>玩家已申请但尚未审批通过的俱乐部列表。</summary>
        public static List<ClubInfo> GetAppliedClubs(string nickname)
        {
            var result = new List<ClubInfo>();
            if (string.IsNullOrEmpty(nickname)) return result;
            var clubs = Data.Clubs;
            uint userNo = PlayerIdentity.Find(nickname);
            foreach (ClubInfo club in clubs)
            {
                foreach (ClubMember waiting in club.Waiting)
                {
                    if (IsPlayer(waiting, nickname, userNo))
                    {
                        result.Add(club);
                        break;
                    }
                }
            }
            return result;
        }

        /// <summary>请求里带俱乐部编号就按编号取，否则回退到玩家所在俱乐部。</summary>
        public static ClubInfo Resolve(uint clubId, string nickname)
        {
            if (clubId > 0)
            {
                return Get(clubId);
            }
            // 是否加入俱乐部只认 ClubStore 中的真实俱乐部，玩家资料里的 ClubCode/ClubName
            // 只是展示用的同步字段（旧存档还可能留着默认值），绝不能据此伪造俱乐部。
            return GetByNickname(nickname);
        }

        /// <summary>会长：优先取 5 号职位成员，兼容旧数据里只有 Leader 字段的情况。</summary>
        public static string LeaderOf(ClubInfo club)
        {
            if (club == null) return "";
            ClubMember leader = club.Members.Find(m => m.Grade == 5);
            if (leader != null) return leader.Nickname;
            if (!string.IsNullOrEmpty(club.Leader)) return club.Leader;
            return club.Members.Count > 0 ? club.Members[0].Nickname : "";
        }

        public static int GradeOf(ClubInfo club, string nickname)
        {
            ClubMember member = GetMember(club, nickname);
            return member == null ? 0 : member.Grade;
        }

        /// <summary>5=会长，4=管理；二者可管理成员与审批。</summary>
        public static bool CanManage(ClubInfo club, string nickname)
        {
            return GradeOf(club, nickname) >= 4;
        }

        public static bool IsLeader(ClubInfo club, string nickname)
        {
            return GradeOf(club, nickname) == 5;
        }

        /// <summary>分页列出全部俱乐部（可按名称过滤）。</summary>
        public static List<ClubInfo> GetPage(string keyword, int page, int pageSize, out int total)
        {
            List<ClubInfo> all = Data.Clubs;
            var filtered = new List<ClubInfo>();
            foreach (ClubInfo club in all)
            {
                if (!string.IsNullOrEmpty(keyword)
                    && club.Name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }
                filtered.Add(club);
            }
            total = filtered.Count;
            if (page < 0) page = 0;
            if (pageSize <= 0) pageSize = 15;
            long from = (long)page * pageSize;
            if (from >= filtered.Count) return new List<ClubInfo>();
            int count = Math.Min(pageSize, filtered.Count - (int)from);
            return filtered.GetRange((int)from, count);
        }

        // ---------------------------------------------------------------- 变更

        private static void SyncProfile(string nickname, ClubInfo club)
        {
            var config = ProfileService.GetProfileConfig(nickname);
            if (config?.Rider == null) return;
            config.Rider.ClubCode = club.Id;
            config.Rider.ClubName = club.Name;
            config.Rider.ClubIntro = club.Intro;
            config.Rider.ClubMark_LOGO = club.Logo;
            config.Rider.ClubMark_LINE = club.Line;
            ProfileService.Save(nickname, config);
        }

        private static void ClearProfile(string nickname, DateTime? leftAtUtc = null)
        {
            if (string.IsNullOrEmpty(nickname)) return;
            var config = ProfileService.GetProfileConfig(nickname);
            if (config?.Rider == null) return;
            config.Rider.ClubCode = 0;
            config.Rider.ClubName = "";
            config.Rider.ClubIntro = "";
            config.Rider.ClubMark_LOGO = 0;
            config.Rider.ClubMark_LINE = 0;
            config.Rider.ClubLeftAtUtc = leftAtUtc;
            ProfileService.Save(nickname, config);
        }

        /// <summary>把俱乐部资料同步给所有成员（改名/简介/队标后必须调用）。</summary>
        public static void SyncAllMembers(ClubInfo club)
        {
            if (club == null) return;
            foreach (ClubMember member in club.Members)
            {
                SyncProfile(member.Nickname, club);
            }
        }

        /// <summary>创建俱乐部：玩家不能已有俱乐部，名称也不能重复。</summary>
        public static ClubInfo Create(string nickname, string name, string intro, int logo, int line, out uint remaining)
        {
            return Create(nickname, name, intro, logo, line, out remaining, out _);
        }

        internal static ClubInfo Create(string nickname, string name, string intro, int logo, int line,
            out uint remaining, out ClubCreateResult result)
        {
            name = name?.Trim();
            remaining = 0;
            result = ClubCreateResult.Unavailable;
            uint userNo = PlayerIdentity.FindCurrent(nickname);
            if (userNo == 0) return null;
            lock (Gate)
            {
                var config = ProfileService.GetProfileConfig(nickname);
                remaining = config?.Rider?.Lucci ?? 0;
                if (GetByNickname(nickname) != null)
                {
                    result = ClubCreateResult.AlreadyMember;
                    return null;
                }
                if (string.IsNullOrEmpty(name) || remaining < CreateCost)
                {
                    Log.Info($"[Club] {nickname} 无法创建：名称为空={string.IsNullOrEmpty(name)}，金币={remaining}，创建费用={CreateCost}");
                    return null;
                }
                if (HasLeaveCooldown(nickname))
                {
                    Log.Info($"[Club] {nickname} 无法创建：仍在退会冷却，退出时间={config.Rider.ClubLeftAtUtc:O}");
                    return null;
                }
                if (GetAppliedClubs(nickname).Count != 0)
                {
                    Log.Info($"[Club] {nickname} 无法创建：仍有待审批的入会申请");
                    return null;
                }
                foreach (ClubInfo existing in Data.Clubs)
                {
                    if (SameName(existing.Name, name))
                    {
                        result = ClubCreateResult.DuplicateName;
                        return null;
                    }
                }
                const int initialLevel = 1;
                var club = new ClubInfo
                {
                    Id = Data.NextId++,
                    Name = name,
                    Intro = intro ?? "",
                    Logo = logo,
                    Line = line,
                    Leader = nickname,
                    CreatedAt = DateTime.Now,
                    ActivityWeek = GetActivityWeek(DateTimeOffset.UtcNow),
                    Level = initialLevel,
                    RiderCenterLevel = initialLevel,
                    MaxMembers = MemberLimitForLevel(initialLevel),
                    MaxActivity = ActivityLimitForLevel(initialLevel),
                };
                club.Members.Add(new ClubMember
                {
                    UserNo = userNo,
                    Nickname = nickname,
                    Grade = 5,
                    JoinDate = DateTime.Now,
                });
                if (!SavePurchase(club, nickname, config, CreateCost))
                {
                    remaining = config.Rider.Lucci;
                    Log.Warn($"[Club] {nickname} 无法创建：俱乐部未能保存或创建费用未能扣款");
                    return null;
                }
                remaining = config.Rider.Lucci;
                _data.Clubs.Add(club);
                SyncProfile(nickname, club);
                result = ClubCreateResult.Ok;
                Log.Info($"[Club] {nickname} 创建俱乐部 {club.Id} {club.Name}");
                return club;
            }
        }

        /// <summary>
        /// 申请加入指定俱乐部。AutoJoin 打开时直接成为成员；否则进入待审批列表。
        /// 一个玩家同时只能属于一个俱乐部，也不能在多个俱乐部里重复申请。
        /// </summary>
        public static ClubJoinResult Apply(uint clubId, string nickname)
        {
            uint userNo = PlayerIdentity.FindCurrent(nickname);
            if (userNo == 0) return ClubJoinResult.NotFound;
            lock (Gate)
            {
                ClubInfo club = Get(clubId);
                if (club == null) return ClubJoinResult.NotFound;
                if (GetByNickname(nickname) != null) return ClubJoinResult.AlreadyMember;
                if (HasLeaveCooldown(nickname)) return ClubJoinResult.LeaveCooldown;
                if (GetPendingApplication(nickname) != null) return ClubJoinResult.AlreadyApplied;
                if (club.Members.Count >= club.MaxMembers) return ClubJoinResult.Full;
                if (club.AutoJoin == 0 && club.Waiting.Count >= WaitingCapacity) return ClubJoinResult.WaitingFull;

                var member = new ClubMember
                {
                    UserNo = userNo,
                    Nickname = nickname,
                    Grade = club.AutoJoin == 0 ? 1 : 2,
                    JoinDate = DateTime.Now,
                };
                if (club.AutoJoin != 0)
                {
                    club.Members.Add(member);
                }
                else
                {
                    club.Waiting.Add(member);
                }
                if (!Save(club, waitingChanged: club.AutoJoin == 0)) return ClubJoinResult.NotFound;
                if (club.AutoJoin != 0) SyncProfile(nickname, club);
                Log.Info($"[Club] {nickname} 申请加入 {club.Id} {club.Name}（autoJoin={club.AutoJoin}）");
                return ClubJoinResult.Ok;
            }
        }

        public static bool CancelApply(uint clubId, string nickname)
        {
            lock (Gate)
            {
                ClubInfo club = Get(clubId);
                uint userNo = PlayerIdentity.Find(nickname);
                return club != null && club.Waiting.RemoveAll(m => IsPlayer(m, nickname, userNo)) != 0
                    && Save(club, waitingChanged: true);
            }
        }

        /// <summary>审批：approve=true 同意并加入成员，false 拒绝。</summary>
        public static bool ProcessWaiting(string actor, uint userNo, bool approve)
        {
            lock (Gate)
            {
                ClubInfo club = GetByNickname(actor);
                if (!CanManage(club, actor)) return false;
                ClubMember waiting = club.Waiting.Find(m => userNo != 0 && m.FixedUserNo == userNo);
                if (waiting == null) return false;
                if (approve && (club.Members.Count >= club.MaxMembers || GetByNickname(waiting.Nickname) != null
                    || club.Members.Exists(m => m.FixedUserNo == userNo))) return false;
                club.Waiting.Remove(waiting);
                if (approve)
                {
                    waiting.Grade = 2;
                    waiting.JoinDate = DateTime.Now;
                    club.Members.Add(waiting);
                }
                if (!Save(club, waitingChanged: true)) return false;
                if (approve) SyncProfile(waiting.Nickname, club);
                return true;
            }
        }

        /// <summary>调整成员职位。会长只能由转让产生，不能通过改职位创建第二个 5。</summary>
        public static bool UpdateGrade(string actor, uint userNo, short previousGrade, short grade)
        {
            lock (Gate)
            {
                ClubInfo club = GetByNickname(actor);
                int actorGrade = GradeOf(club, actor);
                if (actorGrade < 4 || grade < 2 || grade > 5) return false;
                ClubMember member = club.Members.Find(m => userNo != 0 && m.FixedUserNo == userNo);
                if (member == null || member.Grade != previousGrade || member.Grade >= actorGrade
                    || (actorGrade < 5 && grade >= 4)) return false;
                DateTime now = DateTime.Now;
                if (grade == 5)
                {
                    ClubMember leader = GetMember(club, actor);
                    leader.Grade = 4;
                    leader.GradeChangedAt = now;
                    club.Leader = member.Nickname;
                }
                member.Grade = grade;
                member.GradeChangedAt = now;
                return Save(club);
            }
        }

        /// <summary>踢出成员。会长不能被踢。</summary>
        public static bool Kick(uint clubId, string actor, uint userNo)
        {
            lock (Gate)
            {
                ClubInfo club = Get(clubId);
                if (club == null) return false;
                ClubMember member = club.Members.Find(m => userNo != 0 && m.FixedUserNo == userNo);
                int actorGrade = GradeOf(club, actor);
                if (actorGrade < 4 || member == null || member.Grade >= actorGrade) return false;
                club.Members.Remove(member);
                bool waitingChanged = club.Waiting.RemoveAll(m => m.FixedUserNo == userNo) != 0;
                if (!Save(club, waitingChanged: waitingChanged)) return false;
                ClearProfile(member.Nickname);
                return true;
            }
        }

        /// <summary>
        /// 退出指定俱乐部。会长退出时自动把职位转给剩余成员中职位最高者；
        /// 没有剩余成员则俱乐部一并删除。
        /// </summary>
        public static bool Leave(string nickname, uint clubId)
        {
            if (string.IsNullOrEmpty(nickname)) return false;
            lock (Gate)
            {
                ClubInfo club = Resolve(clubId, nickname);
                if (club == null) return false;
                ClubMember member = GetMember(club, nickname);
                if (member == null) return false;
                club.Members.Remove(member);
                bool waitingChanged = club.Waiting.RemoveAll(m => IsPlayer(m, nickname, member.UserNo)) != 0;

                bool dissolved = club.Members.Count == 0;
                if (dissolved)
                {
                    if (!Delete(club)) return false;
                }
                else
                {
                    if (member.Grade == 5)
                    {
                        ClubMember next = club.Members.OrderByDescending(m => m.Grade).First();
                        next.Grade = 5;
                        next.GradeChangedAt = DateTime.Now;
                        club.Leader = next.Nickname;
                    }
                    if (!Save(club, waitingChanged: waitingChanged)) return false;
                }
                ClearProfile(nickname, dissolved ? null : DateTime.UtcNow);
                return true;
            }
        }

        internal static bool HasLeaveCooldown(string nickname)
        {
            var left = ProfileService.GetProfileConfig(nickname)?.Rider?.ClubLeftAtUtc;
            return left.HasValue && left.Value > DateTime.UtcNow.AddHours(-48);
        }

        /// <summary>解散俱乐部（仅会长）：清除全部成员资料并删除俱乐部。</summary>
        public static bool Dissolve(uint clubId, string nickname)
        {
            lock (Gate)
            {
                ClubInfo club = Get(clubId);
                if (club == null || !IsLeader(club, nickname)) return false;
                if (!Delete(club)) return false;
                foreach (ClubMember member in club.Members)
                {
                    ClearProfile(member.Nickname);
                }
                Log.Info($"[Club] {nickname} 解散俱乐部 {clubId} {club.Name}");
                return true;
            }
        }

        public static bool SetAutoJoin(uint clubId, string nickname, byte state)
        {
            lock (Gate)
            {
                ClubInfo club = Get(clubId);
                if (club == null || !IsLeader(club, nickname) || state > 1) return false;
                byte previous = club.AutoJoin;
                if (previous == state) return true;
                club.AutoJoin = state;
                club.AutoJoinChangedBy = nickname;
                club.AutoJoinChangedAtUtc = DateTime.UtcNow;
                if (!Save(club)) return false;
                Log.Info($"[Club] {nickname} 更新俱乐部 {clubId} 自动加入：{previous} → {state}");
                return true;
            }
        }

        // 国服客户端 clubHouse/stage_stringBag.xml 的 riderCenter_crew1~5。
        internal static int MemberLimitForLevel(int level) => level switch
        {
            2 => 150,
            3 => 200,
            4 => 300,
            5 => 500,
            _ => 100,
        };

        // 官服 1、4、5 级对应 100、300、500 万；按相同比例设置 2、3 级。
        internal static uint ActivityLimitForLevel(int level) => (uint)MemberLimitForLevel(level) * 10000;

        internal static int GetRiderCenterLevel(ClubInfo club)
        {
            if (club == null) return 0;
            if (club.RiderCenterLevel.HasValue) return club.RiderCenterLevel.Value;
            // 旧存档未区分总部和车手中心。已满级且容量为 500 的档案按满级展示。
            return club.Level == MaximumLevel && club.MaxMembers >= MemberLimitForLevel(MaximumLevel)
                ? MaximumLevel : Math.Clamp(club.Level, 1, 4);
        }

        // 升级门槛：预算以万金币计，累计活跃度用原始点数。
        internal static (uint Budget, uint Activity) GetUpgradeRequirements(int targetLevel) => targetLevel switch
        {
            2 => (100u, 1_000_000u),
            3 => (200u, 2_000_000u),
            4 => (300u, 3_000_000u),
            5 => (500u, 5_000_000u),
            _ => (0u, 0u),
        };

        internal static bool Upgrade(string nickname, byte targetLevel, bool riderCenter)
        {
            lock (Gate)
            {
                if (targetLevel < 2 || targetLevel > MaximumLevel) return false;
                ClubInfo club = GetByNickname(nickname);
                if (!IsLeader(club, nickname)) return false;

                int currentRiderCenterLevel = GetRiderCenterLevel(club);
                int currentLevel = riderCenter ? currentRiderCenterLevel : club.Level;
                if (targetLevel != currentLevel + 1) return false;

                var (budget, activity) = GetUpgradeRequirements(targetLevel);
                if (club.Bank < budget || club.Activity < activity) return false;

                if (riderCenter)
                {
                    club.RiderCenterLevel = targetLevel;
                    club.MaxMembers = MemberLimitForLevel(targetLevel);
                    club.MaxActivity = ActivityLimitForLevel(targetLevel);
                }
                else
                {
                    club.RiderCenterLevel = currentRiderCenterLevel;
                    club.Level = targetLevel;
                }
                if (!Save(club)) return false;
                Log.Info($"[Club] {nickname} 升级俱乐部 {club.Id} 的{(riderCenter ? "车手中心" : "总部")}：{currentLevel} → {targetLevel}");
                return true;
            }
        }

        internal static ClubEditResult ChangeName(uint clubId, string nickname, string oldName, string newName)
        {
            newName = newName?.Trim();
            if (newName == null || newName.Length < 2 || newName.Length > 10) return ClubEditResult.Unavailable;
            lock (Gate)
            {
                ClubInfo club = Get(clubId);
                if (!CanManage(club, nickname)) return ClubEditResult.Unavailable;
                if (!SameName(club.Name, oldName) || SameName(club.Name, newName)) return ClubEditResult.ClubChanged;
                if (club.Bank < RenameCost) return ClubEditResult.InsufficientBudget;
                foreach (ClubInfo other in Data.Clubs)
                {
                    if (other != club && SameName(other.Name, newName)) return ClubEditResult.DuplicateName;
                }
                club.Name = newName;
                club.Bank -= RenameCost;
                if (!Save(club, renameFile: true)) return ClubEditResult.Unavailable;
                SyncAllMembers(club);
                Log.Info($"[Club] 俱乐部 {club.Id} 改名：{oldName} → {club.Name}，成员数 {club.Members.Count}");
                return ClubEditResult.Ok;
            }
        }

        public static bool ChangeIntro(uint clubId, string nickname, string intro)
        {
            lock (Gate)
            {
                ClubInfo club = Get(clubId);
                if (!CanManage(club, nickname)) return false;
                club.Intro = intro ?? "";
                if (!Save(club)) return false;
                SyncAllMembers(club);
                return true;
            }
        }

        internal static ClubEditResult ChangeMark(uint clubId, string nickname, int oldLogo, int logo, int oldLine, int line)
        {
            lock (Gate)
            {
                ClubInfo club = Get(clubId);
                if (!CanManage(club, nickname) || logo < 0 || line < 0) return ClubEditResult.Unavailable;
                if (club.Logo != oldLogo || club.Line != oldLine || (club.Logo == logo && club.Line == line))
                    return ClubEditResult.ClubChanged;
                if (club.Bank < MarkChangeCost) return ClubEditResult.InsufficientBudget;
                club.Logo = logo;
                club.Line = line;
                club.Bank -= MarkChangeCost;
                if (!Save(club)) return ClubEditResult.Unavailable;
                SyncAllMembers(club);
                return ClubEditResult.Ok;
            }
        }

        internal static void AddRaceActivity(IEnumerable<string> participants)
        {
            var names = participants.Where(nickname => !string.IsNullOrEmpty(nickname))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (names.Count == 0) return;

            lock (Gate)
            {
                DateOnly week = GetActivityWeek(DateTimeOffset.UtcNow);
                RefreshIfNeeded(week);
                bool writeFailed = false;
                foreach (ClubInfo club in _data.Clubs)
                {
                    uint total = 0;
                    foreach (ClubMember member in club.Members)
                    {
                        if (!names.Remove(member.Nickname)) continue;
                        uint amount = (uint)Random.Shared.Next(500, 1001);
                        member.WeeklyActivity = AddActivity(member.WeeklyActivity, amount);
                        member.TotalActivity = AddActivity(member.TotalActivity, amount);
                        total += amount;
                    }
                    if (total != 0)
                    {
                        // 若前面的周重置写盘失败，这次保存会同时写入新周标记和本局增量。
                        club.ActivityWeek ??= week;
                        if (club.ActivityWeek < week) club.ActivityWeek = week;
                        club.WeeklyActivity = AddActivity(club.WeeklyActivity, total);
                        club.Activity = AddActivity(club.Activity, total);
                        if (Save(club, invalidateOnFailure: false))
                            Log.Debug($"[Club] 俱乐部 {club.Id} 本局活跃度 +{total}，本周={club.WeeklyActivity}，累计={club.Activity}");
                        else
                            writeFailed = true;
                    }
                    if (names.Count == 0) break;
                }
                if (writeFailed) Invalidate();
            }
        }

        private static uint AddActivity(uint current, uint amount) =>
            (uint)Math.Min((ulong)current + amount, uint.MaxValue);

        public static int Donate(string nickname, uint units, out ClubInfo club, out uint remaining)
        {
            lock (Gate)
            {
                club = GetByNickname(nickname);
                var config = ProfileService.GetProfileConfig(nickname);
                remaining = config?.Rider?.Lucci ?? 0;
                ClubMember member = GetMember(club, nickname);
                uint userNo = PlayerIdentity.FindCurrent(nickname);
                if (member == null || userNo == 0) return 13;
                if (units is not (1 or 3 or 5 or 10)) return 14;
                uint cost = units * DonationLucciPerUnit;
                if (remaining < cost || club.Bank > uint.MaxValue - units || member.Donated > uint.MaxValue - units)
                    return 14;
                club.Bank += units;
                member.Donated += units;
                club.Donations.Insert(0, new ClubDonation
                {
                    UserNo = userNo,
                    Nickname = member.Nickname,
                    Date = DateTime.Now
                });
                if (club.Donations.Count > 10) club.Donations.RemoveAt(10);
                bool saved = SavePurchase(club, nickname, config, cost);
                remaining = config.Rider.Lucci;
                return saved ? 0 : 14;
            }
        }

        private static bool SavePurchase(ClubInfo club, string nickname, ProfileConfig config, uint amount)
        {
            uint previous = config.Rider.Lucci;
            if (previous < amount)
            {
                Invalidate();
                return false;
            }
            config.Rider.Lucci = previous - amount;
            if (ProfileService.TrySave(nickname, config))
            {
                if (Save(club)) return true;
                config.Rider.Lucci = previous;
                if (!ProfileService.TrySave(nickname, config))
                    Log.Error($"[ClubStore] {nickname} 的俱乐部扣款退款未能写入档案");
            }
            else
            {
                config.Rider.Lucci = previous;
                Invalidate();
            }
            return false;
        }
    }
}
