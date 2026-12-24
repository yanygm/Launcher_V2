using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace KartRider.Logging
{
    /// <summary>
    /// 控制台重定向 + 崩溃转储。
    ///
    /// 原实现把所有 Console 输出无界追加进 StringBuilder（且非线程安全），
    /// 每包一行 hex 时一小时能涨到 GB 级。
    /// 现在：固定容量环形缓冲（只保留最近 N 行，供崩溃时落盘），写入加锁。
    /// </summary>
    public class CachedConsoleWriter : TextWriter
    {
        private const int MaxLines = 50000;
        private const int MaxLineLength = 4096;

        public static CachedConsoleWriter cachedWriter;

        private readonly TextWriter _originalOut;
        private readonly Queue<string> _lines = new Queue<string>(1024);
        private readonly object _gate = new object();
        private readonly Dictionary<object, string> _progressRows = new();
        private int _drawnRows;
        private int _drawnWidth;
        private bool _canDrawProgress;

        public CachedConsoleWriter(TextWriter originalOut)
        {
            _originalOut = originalOut;
            _canDrawProgress = OperatingSystem.IsWindows() && !Console.IsOutputRedirected;
        }

        public override Encoding Encoding => _originalOut.Encoding;

        public string Cache
        {
            get
            {
                lock (_gate)
                {
                    var sb = new StringBuilder();
                    foreach (string line in _lines)
                    {
                        sb.AppendLine(line);
                    }
                    return sb.ToString();
                }
            }
        }

        public void ClearCache()
        {
            lock (_gate)
            {
                _lines.Clear();
            }
        }

        public override void Write(char value) => Write(value.ToString());

        public override void Write(string value) => WriteOutput(value, newline: false);

        public override void WriteLine(string value) => WriteOutput(value, newline: true);

        public override void WriteLine() => WriteOutput(null, newline: true);

        private void WriteOutput(string value, bool newline)
        {
            lock (_gate)
            {
                EraseProgress();
                try
                {
                    if (newline)
                        _originalOut.WriteLine(value);
                    else
                        _originalOut.Write(value);
                }
                catch
                {
                }
                Append(value);
                DrawProgress();
            }
        }

        internal bool ShowProgress(object key, string text)
        {
            lock (_gate)
            {
                if (!_canDrawProgress)
                    return false;

                _progressRows[key] = text;
                EraseProgress();
                DrawProgress();
                return _canDrawProgress;
            }
        }

        internal void RemoveProgress(object key)
        {
            lock (_gate)
            {
                if (_progressRows.Remove(key))
                {
                    EraseProgress();
                    DrawProgress();
                }
            }
        }

        // 进度块始终在普通日志下方，光标停在块后的空白行。
        // 普通输出、进度刷新共用同一把锁，进度帧不进入日志缓存。
        private void EraseProgress()
        {
            if (_drawnRows == 0)
                return;

            try
            {
                var (_, bottom) = Console.GetCursorPosition();
                int top = Math.Max(0, bottom - _drawnRows);
                string blank = new string(' ', Math.Min(_drawnWidth, Console.BufferWidth - 1));
                for (int row = top; row < bottom; row++)
                {
                    Console.SetCursorPosition(0, row);
                    _originalOut.Write(blank);
                }
                Console.SetCursorPosition(0, top);
            }
            catch (Exception ex) when (ex is IOException or ArgumentOutOfRangeException or InvalidOperationException)
            {
                _canDrawProgress = false;
            }
            finally
            {
                _drawnRows = 0;
            }
        }

        private void DrawProgress()
        {
            if (!_canDrawProgress || _progressRows.Count == 0)
                return;

            try
            {
                if (Console.CursorLeft != 0)
                    return; // 等普通输出写完当前行，避免切断一条日志。

                int width = Math.Min(Console.WindowWidth, Console.BufferWidth) - 1;
                int maxRows = Math.Min(Console.WindowHeight, Console.BufferHeight) - 1;
                if (width <= 0 || _progressRows.Count > maxRows)
                {
                    _canDrawProgress = false;
                    return;
                }

                _drawnWidth = width;
                foreach (string text in _progressRows.Values)
                {
                    _originalOut.WriteLine(FitProgressRow(text, width));
                    _drawnRows++;
                }
            }
            catch (Exception ex) when (ex is IOException or ArgumentOutOfRangeException or InvalidOperationException)
            {
                _drawnRows = 0;
                _canDrawProgress = false;
            }
        }

        private static string FitProgressRow(string text, int width)
        {
            var row = new StringBuilder();
            foreach (var rune in text.EnumerateRunes())
            {
                // 保守地为非 ASCII 字符留两列，避免中文路径撑到下一行。
                width -= rune.IsAscii ? 1 : 2;
                if (width < 0)
                    break;
                row.Append(Rune.IsControl(rune) ? " " : rune.ToString());
            }
            return row.ToString();
        }

        private void Append(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }
            if (text.Length > MaxLineLength)
            {
                text = text.Substring(0, MaxLineLength) + "…(截断)";
            }
            if (_lines.Count >= MaxLines)
            {
                _lines.Dequeue();
            }
            _lines.Enqueue(text.TrimEnd('\r', '\n'));
        }

        public static void SaveToFile()
        {
            try
            {
                if (cachedWriter == null)
                {
                    return;
                }
                string text = cachedWriter.Cache;
                if (string.IsNullOrEmpty(text))
                {
                    return;
                }
                string fileName = Path.Combine(AppContext.BaseDirectory, $"{DateTime.Now:yyyyMMddHHmmss}.log");
                // 带 BOM：避免 Notepad / PowerShell 5.1 把 UTF-8 当 ANSI 显示成乱码
                File.WriteAllText(fileName, text, new UTF8Encoding(true));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"保存日志失败: {ex.Message}");
            }
        }

        public static void ForceSaveAndClear()
        {
            if (cachedWriter == null)
            {
                return;
            }
            SaveToFile();
            cachedWriter.ClearCache();
        }
    }
}
