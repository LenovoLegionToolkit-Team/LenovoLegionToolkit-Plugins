using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.System.Management;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Plugin.CustomFanCurve
{
    public interface ICustomFanHardware
    {
        bool IsSupported { get; }
        bool DefaultWriteRpmInHundreds { get; }
        bool DidProbeFans { get; }
        IReadOnlyList<int> AvailableFanIds { get; }
        Dictionary<int, int> MaxRpms { get; }
        Task InitializeAsync(IReadOnlyDictionary<int, int> savedMaxRpms);
        Dictionary<int, int> GetDiscoveredMaxRpms();
        int GetMaxRpm(int fanId);
        int GetMinRpm(int fanId);
        Task SetFanRpmAsync(int fanId, int rpm);
        Task<int> GetFanRpmAsync(int fanId);
        int GetRpmStep(int fanId);
        Task RestoreAutoAsync();
        CustomFanCurveConfigManager ConfigManager { get; set; }
    }

    internal class CustomFanHardware : ICustomFanHardware
    {
        private readonly ConcurrentDictionary<int, int> _maxRpms = new();
        private readonly ConcurrentDictionary<int, int> _minRpms = new();
        private readonly ConcurrentDictionary<int, CapabilityID> _capabilityIds = new();
        private int[] _fanIds = Array.Empty<int>();

        private readonly ConcurrentDictionary<int, int> _tableMaxRpms = new();
        private readonly ConcurrentDictionary<int, int> _tableMinRpms = new();
        private readonly ConcurrentDictionary<int, int> _tableRpmSteps = new();

        private const int FanSpeedUnitRpm = 100;

        public CustomFanCurveConfigManager ConfigManager { get; set; } = null!;
        public bool IsSupported { get; private set; }
        public bool DefaultWriteRpmInHundreds { get; private set; }
        public bool DidProbeFans { get; private set; }
        public IReadOnlyList<int> AvailableFanIds => Volatile.Read(ref _fanIds);
        public Dictionary<int, int> MaxRpms => new(_maxRpms);

        private void ReadFanTableData()
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM LENOVO_FAN_TABLE_DATA");
                using var results = searcher.Get();
                foreach (ManagementObject instance in results)
                {
                    using (instance)
                    {
                        var fanId = Convert.ToInt32(instance["Fan_Id"]);
                        var maxRpm = Convert.ToInt32(instance["CurrentFanMaxSpeed"]);
                        var minRpm = Convert.ToInt32(instance["CurrentFanMinSpeed"]);
                        var step = Convert.ToInt32(instance["FanSpeedStep"]);

                        if (maxRpm > 0)
                        {
                            _tableMaxRpms[fanId] = _tableMaxRpms.TryGetValue(fanId, out var knownMax) ? Math.Max(knownMax, maxRpm) : maxRpm;
                        }

                        if (minRpm > 0)
                        {
                            _tableMinRpms[fanId] = _tableMinRpms.TryGetValue(fanId, out var knownMin) ? Math.Max(knownMin, minRpm) : minRpm;
                        }

                        if (step > 0)
                        {
                            _tableRpmSteps[fanId] = _tableRpmSteps.TryGetValue(fanId, out var knownStep) ? Math.Max(knownStep, step) : step;
                        }

                        Logger.Debug($"Fan{fanId}: firmware fan table min={minRpm} max={maxRpm} step={step}");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"Firmware fan table unavailable: {ex.Message}");
            }
        }

        private volatile bool _initialized;

        public async Task InitializeAsync(IReadOnlyDictionary<int, int> savedMaxRpms)
        {
            if (_initialized)
            {
                Logger.Debug("InitializeAsync skipped, hardware already initialized");
                return;
            }

            var fanTestDataWorks = false;
            var discoveredFanIds = new List<int>();

            ReadFanTableData();
            var machineInfo = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);
            Logger.Debug($"MachineInfo: series={machineInfo.LegionSeries} gen={machineInfo.Generation} type={machineInfo.MachineType ?? "unknown"} bios={machineInfo.BiosVersionRaw ?? "unknown"} smartFanVersion={machineInfo.SmartFanVersion}");

            DefaultWriteRpmInHundreds = _tableRpmSteps.Values.Any(step => step == FanSpeedUnitRpm)
                && machineInfo.SmartFanVersion is > 0 and < 8;

            for (var fanId = 0; fanId <= 5; fanId++)
            {
                try
                {
                    var maxRpm = await WMI.LenovoFanTestData.GetFanMaxSpeedAsync(fanId).ConfigureAwait(false);
                    if (maxRpm > 0)
                    {
                        fanTestDataWorks = true;
                        if (!discoveredFanIds.Contains(fanId)) discoveredFanIds.Add(fanId);
                        _maxRpms[fanId] = maxRpm;

                        var minRpm = await WMI.LenovoFanTestData.GetFanMinSpeedAsync(fanId).ConfigureAwait(false);
                        if (minRpm > 0)
                        {
                            _minRpms[fanId] = minRpm;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Debug($"Fan{fanId}: WMI fan test data failed: {ex.GetType().Name}: {ex.Message}");
                }
            }

            if (fanTestDataWorks)
            {
                Logger.Debug($"Fan discovery: WMI test data succeeded ({_maxRpms.Count} fan(s)): [{string.Join(", ", _maxRpms.Select(kv => $"Fan{kv.Key}={_minRpms.GetValueOrDefault(kv.Key)}..{kv.Value}rpm"))}]");
            }
            else if (savedMaxRpms.Count > 0)
            {
                Logger.Debug($"Fan discovery: WMI fan test data failed, using {savedMaxRpms.Count} saved fallback RPM(s): [{string.Join(", ", savedMaxRpms.Select(kv => $"Fan{kv.Key}={kv.Value}rpm"))}]");
                foreach (var kv in savedMaxRpms)
                {
                    if (!discoveredFanIds.Contains(kv.Key)) discoveredFanIds.Add(kv.Key);
                    _maxRpms[kv.Key] = kv.Value;
                }
            }
            else
            {
                Logger.Debug("Fan discovery: WMI fan test data failed and no saved RPMs, starting slow probe...");
                await ProbeFansAsync(discoveredFanIds);
                DidProbeFans = true;
                if (_maxRpms.Count > 0)
                {
                    Logger.Debug($"Fan discovery: slow probe found {_maxRpms.Count} fan(s): [{string.Join(", ", _maxRpms.Select(kv => $"Fan{kv.Key}={kv.Value}rpm"))}]");
                }
                else
                {
                    Logger.Debug("Fan discovery: slow probe found NO fans!");
                }
            }

            foreach (var fanId in discoveredFanIds)
            {
                _capabilityIds[fanId] = GetCapabilityForFanId(fanId);
            }

            Volatile.Write(ref _fanIds, discoveredFanIds.ToArray());

            IsSupported = await CheckSupportAsync().ConfigureAwait(false);
            Logger.Debug($"Discovery complete: supported={IsSupported} defaultWriteRpmInHundreds={DefaultWriteRpmInHundreds} fans=[{string.Join(", ", Volatile.Read(ref _fanIds).Select(id => $"Fan{id}({_capabilityIds[id]})"))}]");
            _initialized = true;
        }

        public Dictionary<int, int> GetDiscoveredMaxRpms() => new(_maxRpms);

        private async Task ProbeFansAsync(List<int> discoveredFanIds)
        {
            Logger.Debug("Slow probe: scanning fan IDs 1, 2, 4 sequentially...");
            foreach (var fanId in new[] { 1, 2, 4 })
            {
                try
                {
                    var cid = GetCapabilityForFanId(fanId);
                    Logger.Debug($"Fan{fanId}: slow probe starting capability={cid}");

                    var maxRpm = await ProbeMaxRpmAsync(cid).ConfigureAwait(false);
                    await WMI.LenovoOtherMethod.SetFeatureValueAsync(cid, 0).ConfigureAwait(false);
                    Logger.Debug($"Fan{fanId}: slow probe capability={cid} maxRpm={maxRpm}");

                    if (maxRpm > 0)
                    {
                        if (!discoveredFanIds.Contains(fanId)) discoveredFanIds.Add(fanId);
                        _maxRpms[fanId] = maxRpm;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Debug($"Fan{fanId}: slow probe failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        private static CapabilityID GetCapabilityForFanId(int fanId)
        {
            return fanId switch
            {
                2 => CapabilityID.GpuCurrentFanSpeed,
                4 => CapabilityID.SystemCurrentFanSpeed,
                5 => CapabilityID.ExtraSystemCurrentFanSpeed,
                _ => CapabilityID.CpuCurrentFanSpeed,
            };
        }

        private async Task<int> ProbeMaxRpmAsync(CapabilityID cid)
        {
            int maxRpm = 0;

            for (var target = 1000; target <= 10000; target += 1000)
            {
                var actual = await WriteAndWaitStableAsync(cid, target);
                if (actual <= maxRpm + 150)
                {
                    break;
                }

                maxRpm = actual;
            }

            Logger.Debug($"Slow probe coarse scan done: capability={cid} maxRpm={maxRpm}");

            for (var target = maxRpm + 100; target <= maxRpm + 2000; target += 100)
            {
                var actual = await WriteAndWaitStableAsync(cid, target);
                if (actual <= maxRpm + 50)
                {
                    break;
                }

                maxRpm = actual;
            }

            Logger.Debug($"Slow probe fine scan done: capability={cid} finalMaxRpm={maxRpm}");
            return maxRpm;
        }

        private int ToFanSpeedValue(int rpm)
        {
            rpm = Math.Max(0, rpm);

            var settings = ConfigManager?.Settings;
            var writeInHundreds = settings != null
                ? (settings.WriteRpmInHundreds || (!settings.IsWriteRpmInHundredsInitialized && DefaultWriteRpmInHundreds))
                : DefaultWriteRpmInHundreds;
            if (!writeInHundreds)
            {
                return rpm;
            }

            return (int)Math.Round(rpm / (double)FanSpeedUnitRpm);
        }

        private async Task<int> WriteAndWaitStableAsync(CapabilityID cid, int targetRpm)
        {
            await WMI.LenovoOtherMethod.SetFeatureValueAsync(cid, ToFanSpeedValue(targetRpm)).ConfigureAwait(false);

            int lastRead = 0;
            int stableCount = 0;
            for (var i = 0; i < 60; i++)
            {
                await Task.Delay(1000);
                var current = await WMI.LenovoOtherMethod.GetFeatureValueAsync(cid).ConfigureAwait(false);

                if (Math.Abs(current - lastRead) <= 100)
                {
                    stableCount++;
                    if (stableCount >= 3)
                    {
                        return current;
                    }
                }
                else
                {
                    stableCount = 0;
                }

                lastRead = current;
            }

            return lastRead;
        }

        private async Task<bool> CheckSupportAsync()
        {
            if (_maxRpms.Count == 0)
            {
                Logger.Debug("CheckSupport: FAILED — no fans discovered");
                return false;
            }

            try
            {
                var rpm = await WMI.LenovoOtherMethod.GetFeatureValueAsync(CapabilityID.CpuCurrentFanSpeed).ConfigureAwait(false);
                var supported = rpm >= 0;
                Logger.Debug($"CheckSupport: GetFeatureValue(CpuCurrentFanSpeed) returned {rpm}, supported={supported}");
                return supported;
            }
            catch (Exception ex)
            {
                Logger.Debug($"CheckSupport: FAILED — GetFeatureValue(CpuCurrentFanSpeed) threw {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        public int GetMaxRpm(int fanId)
        {
            if (_tableMaxRpms.TryGetValue(fanId, out var tableMax))
            {
                return tableMax;
            }

            return _maxRpms.TryGetValue(fanId, out var r) ? r : 6400;
        }

        public int GetMinRpm(int fanId)
        {
            int hardwareMin = 0;
            if (_tableMinRpms.TryGetValue(fanId, out var tableMin) && tableMin > 0)
            {
                hardwareMin = tableMin;
            }
            else if (_minRpms.TryGetValue(fanId, out var probed) && probed > 0)
            {
                hardwareMin = probed;
            }

            int percent = ConfigManager?.Settings?.MinimumSpeedPercent ?? 15;
            int userMinRpm = (int)Math.Round(GetMaxRpm(fanId) * Math.Clamp(percent, 0, 100) / 100.0);
            int rpm = Math.Max(hardwareMin, userMinRpm);

            int step = GetRpmStep(fanId);
            if (step > 1 && rpm > 0)
            {
                rpm = (int)Math.Ceiling(rpm / (double)step) * step;
            }

            return rpm;
        }

        public int GetRpmStep(int fanId) => _tableRpmSteps.TryGetValue(fanId, out var step) && step > 0 ? step : 1;

        public async Task SetFanRpmAsync(int fanId, int rpm)
        {
            if (!_capabilityIds.TryGetValue(fanId, out var cid))
            {
                return;
            }

            await WMI.LenovoOtherMethod.SetFeatureValueAsync(cid, ToFanSpeedValue(rpm)).ConfigureAwait(false);
        }

        public async Task<int> GetFanRpmAsync(int fanId)
        {
            if (!_capabilityIds.TryGetValue(fanId, out var cid))
            {
                Logger.Debug($"Fan{fanId}: WMI GetFanRpm unavailable (no capability mapping)");
                return 0;
            }

            try
            {
                return await WMI.LenovoOtherMethod.GetFeatureValueAsync(cid).ConfigureAwait(false);
            }
            catch
            {
                return 0;
            }
        }

        public async Task RestoreAutoAsync()
        {
            var fanIds = Volatile.Read(ref _fanIds);
            foreach (var fanId in fanIds)
            {
                try
                {
                    var cid = GetCapabilityForFanId(fanId);
                    await WMI.LenovoOtherMethod.SetFeatureValueAsync(cid, 0).ConfigureAwait(false);
                }
                catch { /* Ignore */ }
            }
        }
    }
}
