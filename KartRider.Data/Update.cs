using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using KartRider.Logging;

namespace KartRider
{
    class Update
    {
        private static readonly Uri[] DownloadRoots =
        [
            new("https://yanygm.github.io/Launcher_V2/"),
            new("https://kart.myany.uk/")
        ];
        private const string DownloadName = "Launcher.exe";
        private const int MirrorProbeTimeoutSeconds = 8;
        private const string StagedFile = "Launcher.new.exe";
        private const string WorkerFile = "LauncherUpdater.exe";
        private const string BackupFile = "Launcher.previous.exe";
        private const string PendingFile = "pending.json";

        private sealed record PendingUpdate(string ExecutableName, string OriginalSha256, string CandidateSha256);

        public static async Task<bool> UpdateDataAsync(bool silent = false)
        {
            string executable = Environment.ProcessPath;
            // 只自更新发布的单文件 EXE，避免把开发构建的 DLL 或 dotnet.exe 替换掉。
            if (string.IsNullOrEmpty(executable)
                || !string.Equals(executable, JsonHelper.GetFilePath(), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetExtension(executable), ".exe", StringComparison.OrdinalIgnoreCase))
                return false;

            string staging = null;
            bool staged = false;
            try
            {
                string updateRoot = Path.Combine(Path.GetDirectoryName(executable), "Update");
                if (TryResumeUpdate(executable, updateRoot))
                    return true;

                using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
                Uri downloadRoot = await SelectDownloadRootAsync(client);
                string md5 = await ReadDigestAsync(client, downloadRoot, DownloadName + ".md5", 32);
                client.DefaultRequestHeaders.CacheControl = new CacheControlHeaderValue { NoCache = true };
                if (HashFile(executable, md5: true) == md5)
                {
                    Log.Info("当前启动器已是最新版本。");
                    return false;
                }

                string sha256 = await ReadDigestAsync(
                    client, downloadRoot, DownloadName + ".sha256?v=" + md5, 64);
                if (!silent && MessageBox.Show(
                    "发现新版本，是否立即更新？\n\n下载校验通过后，启动器将关闭并自动重新打开。",
                    "发现新版本", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    return false;

                string originalSha256 = HashFile(executable);
                staging = Path.Combine(updateRoot, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(staging);
                string candidate = Path.Combine(staging, StagedFile);
                await DownloadLauncherAsync(client, downloadRoot, candidate, sha256);

                if (HashFile(candidate, md5: true) != md5 || HashFile(candidate) != sha256)
                    throw new IOException("下载文件与 web 分支公布的校验值不一致，请稍后重试。");

                var pending = new PendingUpdate(Path.GetFileName(executable), originalSha256, sha256);
                string manifest = Path.Combine(staging, PendingFile);
                File.WriteAllText(manifest + ".tmp", JsonSerializer.Serialize(pending));
                File.Move(manifest + ".tmp", manifest);
                staged = true;
                StartUpdater(executable, staging, pending);
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn($"启动器更新未完成：{ex.Message}");
                if (staged)
                    Console.WriteLine("已保留校验通过的更新，下次打开 Launcher 时重试替换。");
                return false;
            }
            finally
            {
                if (!staged && staging != null)
                    TryDeleteStaging(staging);
            }
        }

        private static bool TryResumeUpdate(string executable, string updateRoot)
        {
            if (!Directory.Exists(updateRoot))
                return false;

            var manifests = Directory.EnumerateDirectories(updateRoot)
                .Where(path => Guid.TryParseExact(Path.GetFileName(path), "N", out _))
                .Select(path => Path.Combine(path, PendingFile))
                .Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc);

            foreach (string manifest in manifests)
            {
                PendingUpdate pending;
                try
                {
                    pending = JsonSerializer.Deserialize<PendingUpdate>(File.ReadAllText(manifest));
                }
                catch (Exception ex) when (ex is IOException or JsonException)
                {
                    Log.Warn($"无法读取待安装的启动器更新：{ex.Message}");
                    continue;
                }

                if (pending == null || !string.Equals(pending.ExecutableName,
                    Path.GetFileName(executable), StringComparison.OrdinalIgnoreCase)
                    || !IsHexDigest(pending.OriginalSha256, 64) || !IsHexDigest(pending.CandidateSha256, 64)
                    || HashFile(executable) != pending.OriginalSha256)
                    continue;

                string staging = Path.GetDirectoryName(manifest);
                string candidate = Path.Combine(staging, StagedFile);
                if (!File.Exists(candidate) || HashFile(candidate) != pending.CandidateSha256)
                {
                    Log.Warn("暂存的启动器更新已缺失或校验失败，将重新检查下载。");
                    File.Delete(manifest);
                    continue;
                }

                Console.WriteLine("正在安装上次已下载的 Launcher 更新...");
                StartUpdater(executable, staging, pending);
                return true;
            }

            return false;
        }

        private static void StartUpdater(string executable, string staging, PendingUpdate pending)
        {
            using var updateLock = OpenUpdateLock(Path.Combine(Path.GetDirectoryName(staging), pending.ExecutableName + ".lock"));
            string worker = Path.Combine(staging, WorkerFile);
            if (!File.Exists(worker) || HashFile(worker) != pending.OriginalSha256)
                File.Copy(executable, worker, overwrite: true);

            using var current = Process.GetCurrentProcess();
            using var updater = StartExecutable(worker, staging, "/apply-update", pending.ExecutableName,
                pending.OriginalSha256, pending.CandidateSha256, current.Id.ToString(),
                current.StartTime.ToUniversalTime().Ticks.ToString());
        }

        private static async Task DownloadLauncherAsync(HttpClient client, Uri downloadRoot, string path, string sha256)
        {
            const double bytesPerMb = 1024 * 1024;
            Console.WriteLine("[Launcher 更新] 开始下载...");
            // 不设整体下载时限；低速连接只要持续有数据就继续等待。
            // 若网络长期完全无数据，单次读取超时后由外层重试重新开始。
            using var timeout = new CancellationTokenSource();
            using var response = await client.GetAsync(new Uri(downloadRoot, DownloadName + "?v=" + sha256),
                HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var output = File.Create(path);
            var console = CachedConsoleWriter.cachedWriter;
            var row = new object();
            var timer = Stopwatch.StartNew();
            var buffer = new byte[64 * 1024];
            long downloaded = 0;
            long? total = response.Content.Headers.ContentLength;
            var nextReport = TimeSpan.Zero;

            try
            {
                int count;
                while ((count = await input.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
                    downloaded += count;
                    if (timer.Elapsed < nextReport)
                        continue;

                    string size = $"{downloaded / bytesPerMb:0.00} MB";
                    string progress = total is > 0
                        ? $"{Math.Min(1, (double)downloaded / total.Value):P0}  {size} / {total.Value / bytesPerMb:0.00} MB"
                        : size;
                    string message = $"[Launcher 更新] 正在下载：{progress}";
                    bool displayed = console?.ShowProgress(row, message) == true;
                    if (!displayed)
                        Console.WriteLine(message);
                    nextReport = timer.Elapsed + TimeSpan.FromMilliseconds(displayed ? 250 : 2000);
                }
            }
            finally
            {
                console?.RemoveProgress(row);
            }

            Console.WriteLine($"[Launcher 更新] 下载完成，正在校验...（{downloaded / bytesPerMb:0.00} MB）");
        }

        public static void ApplyPendingUpdate(string[] args)
        {
            string worker = Environment.ProcessPath;
            if (args.Length != 6 || !string.Equals(Path.GetFileName(worker), WorkerFile, StringComparison.OrdinalIgnoreCase)
                || args[1] != Path.GetFileName(args[1])
                || !string.Equals(Path.GetExtension(args[1]), ".exe", StringComparison.OrdinalIgnoreCase)
                || !IsHexDigest(args[2], 64) || !IsHexDigest(args[3], 64)
                || !int.TryParse(args[4], out int parentId) || !long.TryParse(args[5], out long parentStart))
                return;

            string staging = Path.GetDirectoryName(worker);
            string updateRoot = Path.GetDirectoryName(staging);
            if (!Guid.TryParseExact(Path.GetFileName(staging), "N", out _)
                || !string.Equals(Path.GetFileName(updateRoot), "Update", StringComparison.OrdinalIgnoreCase))
                return;

            string directory = Path.GetDirectoryName(updateRoot);
            string executable = Path.Combine(directory, args[1]);
            string candidate = Path.Combine(staging, StagedFile);
            string replacement = Path.Combine(staging, "Launcher.replacing.exe");
            string backup = Path.Combine(staging, BackupFile);
            string manifest = Path.Combine(staging, PendingFile);
            Log.Init(Path.Combine(directory, "Logs"), LogLevel.Info, packetTrace: false, announce: false);

            if (!WaitForExit(parentId, 30_000, parentStart))
            {
                Log.Warn("旧启动器尚未退出，已保留暂存更新，下次打开时重试。");
                return;
            }

            try
            {
                using var updateLock = OpenUpdateLock(Path.Combine(updateRoot, args[1] + ".lock"));
                if (HashFile(executable) != args[2])
                {
                    Log.Info("启动器已被另一个更新或手动替换，跳过本次更新。");
                    return;
                }

                if (!File.Exists(candidate) || HashFile(candidate) != args[3])
                {
                    Log.Warn("暂存的启动器未通过 SHA256 校验。");
                    File.Delete(manifest);
                    RestartLauncher(executable, directory, staging);
                    return;
                }

                bool replaced = false;
                try
                {
                    // 替换操作消耗工作副本；原下载留给下次启动重试。
                    File.Copy(candidate, replacement, overwrite: true);
                    ReplaceExecutable(replacement, executable, backup);
                    replaced = true;
                    RestartLauncher(executable, directory, staging, verifyStartup: true);
                    Log.Info("启动器更新完成。");
                }
                catch (Exception ex)
                {
                    Log.Warn($"替换或启动新版本失败：{ex.Message}。尝试保留并重启旧版本。");
                    if (File.Exists(backup))
                        File.Move(backup, executable, overwrite: true);

                    if (replaced)
                    {
                        File.Delete(manifest);
                        RestartLauncher(executable, directory, staging);
                    }
                    else
                    {
                        Log.Warn("已保留校验通过的更新，下次手动启动时重试替换。");
                        using var previous = StartExecutable(executable, directory, "/update-deferred");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"更新未能完成：{ex.Message}");
                MessageBox.Show("启动器更新未完成，请关闭其他 Launcher 窗口后重新打开。"
                    + (File.Exists(backup) ? $"\n\n旧版备份：{backup}" : $"\n\n{ex.Message}"),
                    "启动器更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        public static void CleanupOldVersion(string[] args)
        {
            string directory = Path.GetDirectoryName(Environment.ProcessPath);
            if (args.Length == 3 && Guid.TryParseExact(args[1], "N", out _)
                && int.TryParse(args[2], out int workerId) && WaitForExit(workerId, 5_000))
            {
                TryDeleteStaging(Path.Combine(directory, "Update", args[1]));
            }
            else if (args.Length == 1)
            {
                // 兼容 Releases 版留下的备份。
                try { File.Delete(Environment.ProcessPath + ".old"); }
                catch (IOException ex) { Log.Warn($"旧版备份暂无法清理：{ex.Message}"); }
                catch (UnauthorizedAccessException ex) { Log.Warn($"旧版备份暂无法清理：{ex.Message}"); }
            }
        }

        private static async Task<Uri> SelectDownloadRootAsync(HttpClient client)
        {
            using var probeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(MirrorProbeTimeoutSeconds));
            MirrorProbeResult[] results = await Task.WhenAll(
                DownloadRoots.Select(root => ProbeMirrorAsync(client, root, probeTimeout.Token)));
            MirrorProbeResult selected = results
                .Where(result => result.IsValid)
                .OrderByDescending(result => result.BytesPerSecond)
                .FirstOrDefault();
            if (selected != null)
                return selected.Root;

            throw new IOException("所有启动器更新镜像均不可用。");
        }

        private sealed record MirrorProbeResult(Uri Root, bool IsValid, double BytesPerSecond);

        private static async Task<MirrorProbeResult> ProbeMirrorAsync(
            HttpClient client, Uri root, CancellationToken cancellationToken)
        {
            try
            {
                string value = await ReadDigestAsync(
                    client, root, DownloadName + ".md5", 32, cancellationToken);
                if (!IsHexDigest(value, 32))
                    return new MirrorProbeResult(root, false, 0);

                using var request = new HttpRequestMessage(
                    HttpMethod.Get, new Uri(root, DownloadName));
                request.Headers.Range = new RangeHeaderValue(0, 256 * 1024 - 1);
                var timer = Stopwatch.StartNew();
                using var response = await client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();
                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                byte[] buffer = new byte[64 * 1024];
                int bytes = 0;
                while (bytes < 256 * 1024)
                {
                    int count = await stream.ReadAsync(
                        buffer.AsMemory(0, Math.Min(buffer.Length, 256 * 1024 - bytes)),
                        cancellationToken);
                    if (count == 0)
                        break;
                    bytes += count;
                }

                double seconds = Math.Max(timer.Elapsed.TotalSeconds, 0.001);
                return new MirrorProbeResult(root, bytes > 0, bytes / seconds);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                Log.Warn($"启动器更新镜像不可用：{root}（{ex.Message}）");
                return new MirrorProbeResult(root, false, 0);
            }
        }

        private static async Task<string> ReadDigestAsync(
            HttpClient client, Uri root, string path, int length, CancellationToken cancellationToken = default)
        {
            using var response = await client.GetAsync(new Uri(root, path), cancellationToken);
            response.EnsureSuccessStatusCode();
            string value = (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();
            if (!IsHexDigest(value, length))
                throw new IOException("web 分支返回的启动器校验值无效。");
            return value.ToUpperInvariant();
        }

        private static bool IsHexDigest(string value, int length)
        {
            if (value?.Length != length) return false;
            foreach (char c in value)
                if (!Uri.IsHexDigit(c)) return false;
            return true;
        }

        private static string HashFile(string path, bool md5 = false)
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(md5 ? MD5.HashData(stream) : SHA256.HashData(stream));
        }

        private static FileStream OpenUpdateLock(string path)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) when (attempt < 10) { Thread.Sleep(500); }
            }
        }

        private static void ReplaceExecutable(string candidate, string executable, string backup)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Replace(candidate, executable, backup);
                    return;
                }
                catch (IOException ex) when (attempt < 10
                    && (ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
                    && File.Exists(candidate) && File.Exists(executable) && !File.Exists(backup))
                {
                    Thread.Sleep(500);
                }
            }
        }

        private static bool WaitForExit(int processId, int timeout, long? expectedStart = null)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                return (expectedStart.HasValue && process.StartTime.ToUniversalTime().Ticks != expectedStart.Value)
                    || process.WaitForExit(timeout);
            }
            catch (ArgumentException) { return true; }
            catch (InvalidOperationException) { return true; }
            catch (Win32Exception ex)
            {
                // 旧进程可能恰好在读取启动时间时退出。
                return ex.NativeErrorCode == 2 || (!OperatingSystem.IsWindows() && ex.NativeErrorCode == 3);
            }
        }

        private static void RestartLauncher(string executable, string directory, string staging, bool verifyStartup = false)
        {
            using var process = StartExecutable(executable, directory, "/updated",
                Path.GetFileName(staging), Environment.ProcessId.ToString());
            if (verifyStartup && process.WaitForExit(1_500) && process.ExitCode != 0)
                throw new IOException($"新启动器启动后退出（退出码 {process.ExitCode}）。");
        }

        private static Process StartExecutable(string executable, string directory, params string[] arguments)
        {
            var start = new ProcessStartInfo(executable) { WorkingDirectory = directory, UseShellExecute = false };
            foreach (string argument in arguments)
                start.ArgumentList.Add(argument);
            return Process.Start(start) ?? throw new IOException($"无法启动 {Path.GetFileName(executable)}。");
        }

        private static void TryDeleteStaging(string staging)
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (IOException ex) { Log.Warn($"暂无法清理更新目录：{ex.Message}"); }
            catch (UnauthorizedAccessException ex) { Log.Warn($"暂无法清理更新目录：{ex.Message}"); }
        }

        public static async Task<IpInfo> GetCountryAsync()
        {
            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                using var response = await client.GetAsync("https://ipinfo.io/json");
                if (response.IsSuccessStatusCode)
                {
                    string json = await response.Content.ReadAsStringAsync();
                    return JsonSerializer.Deserialize<IpInfo>(json,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                }
                Log.Info($"请求失败，状态码: {response.StatusCode}");
            }
            catch (Exception ex)
            {
                Log.Info($"发生异常: {ex.Message}");
            }
            return null;
        }

        public static async Task<apiUpdate> GetUpdateAsync()
        {
            using var client = new HttpClient();
            try
            {
                string json = await client.GetStringAsync("https://tcgapi.tiancity.com/tcgame/V2/apiUpdate?gameid=4");
                return JsonSerializer.Deserialize<apiUpdate>(json);
            }
            catch (Exception ex)
            {
                Log.Info($"请求或解析失败: {ex.Message}");
                return null;
            }
        }
    }

    public class IpInfo
    {
        public string Ip { get; set; }
        public string City { get; set; }
        public string Region { get; set; }
        public string Country { get; set; }
    }

    public class apiUpdate
    {
        public string game_id { get; set; }
        public string game_name { get; set; }
        public string version { get; set; }
        public string install_pack_time { get; set; }
        public string update_time { get; set; }
        public string download_prefix { get; set; }
        public string update_prefix { get; set; }
    }
}
