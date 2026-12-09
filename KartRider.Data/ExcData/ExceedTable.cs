using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using KartRider.Logging;
using Profile;
using KartRider;

namespace ExcData
{
    /// <summary>
    /// Profile\Exceed.json 的只读配置表（1-11 之外的 defaultExceedType 参数覆盖）。
    ///
    /// 行为与 ModelMax.xml 一致：每次读取都比对文件时间戳，文件被改写后自动重新加载。
    /// V2ExcSpec 里 1-11 是启动器固定分支；其它 ID（含 99/100 及任意自定义值）到这里按 ID 查表，
    /// 查到相同 ID 且字段能解析才使用，否则（文件不存在 / 无此 ID / 格式错误）全部使用启动器 else 分支的兜底值。
    /// JSON 里只写了的字段会覆盖兜底值，未写的字段仍用兜底值。
    ///
    /// 文件格式（键为超越类型号，值里的字段名与 KartSpec 属性同名）：
    /// {
    ///   "99": {
    ///     "chargeInstAccelGaugeByBoost": 0.024,
    ///     "instAccelFactor": 1.19,
    ///     "chargerSystemUseTime": 3000
    ///   },
    ///   "100": {
    ///     "chargeInstAccelGaugeByWall": 0.1
    ///   }
    /// }
    /// </summary>
    public static class ExceedTable
    {
        public sealed class Spec
        {
            public float? chargeInstAccelGaugeByBoost { get; set; }
            public float? chargeInstAccelGaugeByGrip { get; set; }
            public float? chargeInstAccelGaugeByWall { get; set; }
            public float? instAccelFactor { get; set; }
            public int? instAccelGaugeCooldownTime { get; set; }
            public float? instAccelGaugeLength { get; set; }
            public float? instAccelGaugeMinUsable { get; set; }
            public float? instAccelGaugeMinVelBound { get; set; }
            public float? instAccelGaugeMinVelLoss { get; set; }
            public byte? useExtendedAfterBoosterMore { get; set; }
            public int? wallCollGaugeCooldownTime { get; set; }
            public float? wallCollGaugeMaxVelLoss { get; set; }
            public float? wallCollGaugeMinVelBound { get; set; }
            public float? wallCollGaugeMinVelLoss { get; set; }
            public float? chargeInstAccelGaugeByWallAdded { get; set; }
            public float? chargeInstAccelGaugeByBoostAdded { get; set; }
            public int? chargerSystemboosterUseCount { get; set; }
            public float? chargerSystemUseTime { get; set; }
            public float? chargeBoostBySpeedAdded { get; set; }
            public float? driftGaugeFactor { get; set; }
            public float? chargeAntiCollideBalance { get; set; }
        }

        /// <summary>启动器 else 分支的兜底值：JSON 未命中或字段未写时使用。</summary>
        private static readonly Spec Fallback = new Spec
        {
            chargeInstAccelGaugeByBoost = 0.02f,
            chargeInstAccelGaugeByGrip = 0.06f,
            chargeInstAccelGaugeByWall = 0.15f,
            instAccelFactor = 1.11f,
            instAccelGaugeCooldownTime = 3000,
            instAccelGaugeLength = 2500f,
            instAccelGaugeMinUsable = 750f,
            instAccelGaugeMinVelBound = 0f,
            instAccelGaugeMinVelLoss = 50f,
            useExtendedAfterBoosterMore = (byte)(false ? 1 : 0),
            wallCollGaugeCooldownTime = 3000,
            wallCollGaugeMaxVelLoss = 200f,
            wallCollGaugeMinVelBound = 200f,
            wallCollGaugeMinVelLoss = 50f,

            chargeInstAccelGaugeByWallAdded = 0f,
            chargeInstAccelGaugeByBoostAdded = 0f,
            chargerSystemboosterUseCount = 0,
            chargerSystemUseTime = 0,
            chargeBoostBySpeedAdded = 0f,
            driftGaugeFactor = 0f,
            chargeAntiCollideBalance = 1f,
        };

        private static readonly object Gate = new object();
        private static Dictionary<string, Spec> _map = new Dictionary<string, Spec>(StringComparer.Ordinal);
        private static DateTime _fileStamp = DateTime.MinValue;
        private static string _loadedPath;
        private static bool _loaded;
        private static bool _warnedMissing;

        public static int Count
        {
            get { lock (Gate) return _map.Count; }
        }

        /// <summary>文件被外部改写后强制下次重新加载。</summary>
        public static void Invalidate()
        {
            lock (Gate)
            {
                _loaded = false;
                _fileStamp = DateTime.MinValue;
                _loadedPath = null;
            }
        }

        /// <summary>立即重新加载，返回实际读到的条目数。</summary>
        public static int Reload()
        {
            Invalidate();
            return GetMap().Count;
        }

        /// <summary>按 ID 查 JSON；命中且字段有效就用它，否则用启动器 else 分支的兜底值。</summary>
        public static void Apply(int type, KartSpec kart)
        {
            if (kart == null)
            {
                return;
            }

            Spec file = null;
            if (GetMap().TryGetValue(type.ToString(CultureInfo.InvariantCulture), out Spec found) && HasValues(found))
            {
                file = found;
            }

            kart.chargeInstAccelGaugeByBoost = F(file?.chargeInstAccelGaugeByBoost, Fallback.chargeInstAccelGaugeByBoost);
            kart.chargeInstAccelGaugeByGrip = F(file?.chargeInstAccelGaugeByGrip, Fallback.chargeInstAccelGaugeByGrip);
            kart.chargeInstAccelGaugeByWall = F(file?.chargeInstAccelGaugeByWall, Fallback.chargeInstAccelGaugeByWall);
            kart.instAccelFactor = F(file?.instAccelFactor, Fallback.instAccelFactor);
            kart.instAccelGaugeCooldownTime = I(file?.instAccelGaugeCooldownTime, Fallback.instAccelGaugeCooldownTime);
            kart.instAccelGaugeLength = F(file?.instAccelGaugeLength, Fallback.instAccelGaugeLength);
            kart.instAccelGaugeMinUsable = F(file?.instAccelGaugeMinUsable, Fallback.instAccelGaugeMinUsable);
            kart.instAccelGaugeMinVelBound = F(file?.instAccelGaugeMinVelBound, Fallback.instAccelGaugeMinVelBound);
            kart.instAccelGaugeMinVelLoss = F(file?.instAccelGaugeMinVelLoss, Fallback.instAccelGaugeMinVelLoss);
            kart.useExtendedAfterBoosterMore = B(file?.useExtendedAfterBoosterMore, Fallback.useExtendedAfterBoosterMore);
            kart.wallCollGaugeCooldownTime = I(file?.wallCollGaugeCooldownTime, Fallback.wallCollGaugeCooldownTime);
            kart.wallCollGaugeMaxVelLoss = F(file?.wallCollGaugeMaxVelLoss, Fallback.wallCollGaugeMaxVelLoss);
            kart.wallCollGaugeMinVelBound = F(file?.wallCollGaugeMinVelBound, Fallback.wallCollGaugeMinVelBound);
            kart.wallCollGaugeMinVelLoss = F(file?.wallCollGaugeMinVelLoss, Fallback.wallCollGaugeMinVelLoss);
            kart.chargeInstAccelGaugeByWallAdded = F(file?.chargeInstAccelGaugeByWallAdded, Fallback.chargeInstAccelGaugeByWallAdded);
            kart.chargeInstAccelGaugeByBoostAdded = F(file?.chargeInstAccelGaugeByBoostAdded, Fallback.chargeInstAccelGaugeByBoostAdded);
            kart.chargerSystemboosterUseCount = I(file?.chargerSystemboosterUseCount, Fallback.chargerSystemboosterUseCount);
            kart.chargerSystemUseTime = F(file?.chargerSystemUseTime, Fallback.chargerSystemUseTime);
            kart.chargeBoostBySpeedAdded = F(file?.chargeBoostBySpeedAdded, Fallback.chargeBoostBySpeedAdded);
            kart.driftGaugeFactor = F(file?.driftGaugeFactor, Fallback.driftGaugeFactor);
            kart.chargeAntiCollideBalance = F(file?.chargeAntiCollideBalance, Fallback.chargeAntiCollideBalance);
        }

        private static float F(float? value, float? fallback) => value ?? fallback ?? 0f;
        private static int I(int? value, int? fallback) => value ?? fallback ?? 0;
        private static byte B(byte? value, byte? fallback) => value ?? fallback ?? 0;

        /// <summary>条目至少要写一个字段才算有效配置，否则按未命中处理。</summary>
        private static bool HasValues(Spec spec)
        {
            if (spec == null) return false;
            foreach (var property in typeof(Spec).GetProperties())
            {
                if (property.GetValue(spec) != null) return true;
            }
            return false;
        }

        private static Dictionary<string, Spec> GetMap()
        {
            string path = FileName.Exceed_LoadFile;
            lock (Gate)
            {
                DateTime stamp = DateTime.MinValue;
                try
                {
                    if (File.Exists(path))
                    {
                        stamp = File.GetLastWriteTimeUtc(path);
                    }
                }
                catch
                {
                }

                if (_loaded
                    && string.Equals(_loadedPath, path, StringComparison.OrdinalIgnoreCase)
                    && stamp == _fileStamp)
                {
                    return _map;
                }

                _loaded = true;
                _loadedPath = path;
                _fileStamp = stamp;
                _map = Load(path);
                return _map;
            }
        }

        private static Dictionary<string, Spec> Load(string path)
        {
            var map = new Dictionary<string, Spec>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                lock (Gate)
                {
                    if (!_warnedMissing)
                    {
                        _warnedMissing = true;
                        Log.Debug($"[Exceed] {path} 不存在，1-11 之外的类型使用启动器兜底值");
                    }
                }
                return map;
            }

            try
            {
                Dictionary<string, Spec> root = JsonHelper.DeserializeNoBom<Dictionary<string, Spec>>(path);
                if (root == null)
                {
                    Log.Warn($"[Exceed] {path} 内容为空或格式错误，1-11 之外的类型使用启动器兜底值");
                    return map;
                }
                foreach (KeyValuePair<string, Spec> item in root)
                {
                    string key = item.Key == null ? "" : item.Key.Trim();
                    if (!int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    {
                        Log.Warn($"[Exceed] 忽略非数字 ID：{item.Key}");
                        continue;
                    }
                    if (!HasValues(item.Value)) continue;
                    map[key] = item.Value;
                }
                Log.Info($"[Exceed] 已加载 {map.Count} 条参数覆盖：{path}");
            }
            catch (Exception ex)
            {
                Log.Error($"[Exceed] 读取 {path} 失败，1-11 之外的类型使用启动器兜底值", ex);
            }
            return map;
        }
    }
}
