using System;
using System.Diagnostics;
using System.IO;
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
        private const string DownloadRoot = "https://raw.githubusercontent.com/yanygm/Launcher_V2/web/";
        private const string DownloadName = "Launcher.exe";
        private const string StagedFile = "Launcher.new.exe";
        private const string WorkerFile = "LauncherUpdater.exe";
        private const string BackupFile = "Launcher.previous.exe";

        public static async Task<bool> UpdateDataAsync(bool silent = false)
        {
            string executable = Environment.ProcessPath;
            // 只自更新发布的单文件 EXE，避免把开发构建的 DLL 或 dotnet.exe 替换掉。
            if (string.IsNullOrEmpty(executable)
                || !string.Equals(executable, JsonHelper.GetFilePath(), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetExtension(executable), ".exe", StringComparison.OrdinalIgnoreCase))
                return false;

            string staging = null;
            bool handedOff = false;
            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                client.DefaultRequestHeaders.CacheControl = new CacheControlHeaderValue { NoCache = true };
                string md5 = await ReadDigestAsync(client, DownloadName + ".md5", 32);
                if (HashFile(executable, md5: true) == md5)
                {
                    Log.Info("当前启动器已是最新版本。");
                    return false;
                }

                string sha256 = await ReadDigestAsync(client, DownloadName + ".sha256?v=" + md5, 64);
                if (!silent && MessageBox.Show(
                    "发现新版本，是否立即更新？\n\n下载校验通过后，启动器将关闭并自动重新打开。",
                    "发现新版本", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    return false;

                string originalSha256 = HashFile(executable);
                staging = Path.Combine(Path.GetDirectoryName(executable), "Update", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(staging);
                string candidate = Path.Combine(staging, StagedFile);
                using (var downloadTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(2)))
                using (var response = await client.GetAsync(DownloadRoot + DownloadName + "?v=" + sha256,
                    HttpCompletionOption.ResponseHeadersRead, downloadTimeout.Token))
                {
                    response.EnsureSuccessStatusCode();
                    using var output = File.Create(candidate);
                    await response.Content.CopyToAsync(output, downloadTimeout.Token);
                }

                if (HashFile(candidate, md5: true) != md5 || HashFile(candidate) != sha256)
                    throw new IOException("下载文件与 web 分支公布的校验值不一致，请稍后重试。");

                string worker = Path.Combine(staging, WorkerFile);
                File.Copy(executable, worker);
                using var current = Process.GetCurrentProcess();
                using var updater = StartExecutable(worker, staging, "/apply-update", Path.GetFileName(executable),
                    originalSha256, sha256, current.Id.ToString(), current.StartTime.ToUniversalTime().Ticks.ToString());
                handedOff = true;
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn($"启动器更新未完成：{ex.Message}");
                return false;
            }
            finally
            {
                if (!handedOff && staging != null)
                    TryDeleteStaging(staging);
            }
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
            string backup = Path.Combine(staging, BackupFile);
            Log.Init(Path.Combine(directory, "Logs"), LogLevel.Info, packetTrace: false, announce: false);

            if (!WaitForExit(parentId, 30_000, parentStart))
            {
                Log.Warn("旧启动器尚未退出，已取消替换。");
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

                try
                {
                    if (HashFile(candidate) != args[3])
                        throw new IOException("暂存的启动器未通过 SHA256 校验。");

                    ReplaceExecutable(candidate, executable, backup);
                    RestartLauncher(executable, directory, staging, verifyStartup: true);
                    Log.Info("启动器更新完成。");
                }
                catch (Exception ex)
                {
                    Log.Warn($"替换或启动新版本失败：{ex.Message}。尝试保留并重启旧版本。");
                    if (File.Exists(backup))
                        File.Move(backup, executable, overwrite: true);

                    RestartLauncher(executable, directory, staging);
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"更新未能完成：{ex.Message}");
                MessageBox.Show("启动器更新未完成，请关闭其他 Launcher 窗口后重试。"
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

        private static async Task<string> ReadDigestAsync(HttpClient client, string path, int length)
        {
            string value = (await client.GetStringAsync(DownloadRoot + path)).Trim();
            if (!IsHexDigest(value, length))
                throw new IOException("web 分支返回的启动器校验值无效。");
            return value.ToUpperInvariant();
        }

        private static bool IsHexDigest(string value, int length)
        {
            if (value.Length != length) return false;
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
