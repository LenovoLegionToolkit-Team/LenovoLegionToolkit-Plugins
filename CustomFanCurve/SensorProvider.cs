using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Sensors;

namespace LenovoLegionToolkit.Plugin.CustomFanCurve
{
    internal class SensorProvider : IDisposable
    {
        private readonly SensorsGroupController _controller;
        private readonly ISensorsController? _sensorsController;
        private bool _started;
        private bool _disposed;

        public event Action<HardwareSensorSnapshot>? SensorUpdated;
        public bool IsRunning
        {
            get
            {
                return _started;
            }
        }

        public HardwareSensorSnapshot? LatestSnapshot
        {
            get
            {
                return _controller.Snapshot;
            }
        }

        public SensorProvider(SensorsGroupController controller, ISensorsController? sensorsController = null)
        {
            _controller = controller;
            _sensorsController = sensorsController;
            _controller.SensorsUpdated += OnSensorsUpdated;
        }

        private void OnSensorsUpdated(HardwareSensorSnapshot snapshot)
        {
            if (!_disposed)
            {
                SensorUpdated?.Invoke(snapshot);
            }
        }

        public void Start(int intervalMs)
        {
            if (_started || _disposed)
            {
                return;
            }

            _controller.Start(this, TimeSpan.FromMilliseconds(intervalMs));
            _started = true;
        }

        public void Stop()
        {
            if (!_started)
            {
                return;
            }

            _controller.Stop(this);
            _started = false;
        }

        public async Task<Dictionary<int, int>> GetFanSpeedsAsync(IReadOnlyList<int> fanIds)
        {
            var result = new Dictionary<int, int>();
            if (_sensorsController == null)
            {
                return result;
            }

            try
            {
                var table = await _sensorsController.GetFanSpeedsAsync().ConfigureAwait(false);
                foreach (var fanId in fanIds)
                {
                    if (fanId is 4 or 5)
                    {
                        foreach (var systemFan in table.SystemFans)
                        {
                            if (systemFan.FanId != fanId || systemFan.Speed < 0)
                            {
                                continue;
                            }

                            result[fanId] = systemFan.Speed;
                            break;
                        }
                        continue;
                    }

                    int speed = fanId switch
                    {
                        2 => table.GpuFanSpeed,
                        _ => table.CpuFanSpeed,
                    };
                    if (speed >= 0)
                    {
                        result[fanId] = speed;
                    }
                }
            }
            catch { /* Ignore */ }

            return result;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Stop();
            _controller.SensorsUpdated -= OnSensorsUpdated;
        }
    }
}
