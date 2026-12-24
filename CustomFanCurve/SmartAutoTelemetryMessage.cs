using LenovoLegionToolkit.Lib.Messaging.Messages;

namespace LenovoLegionToolkit.Plugin.CustomFanCurve
{
    public enum SmartAutoThermalLevel
    {
        Unknown,
        Cold,
        Warm,
        Hot,
        Critical
    }

    public enum SmartAutoPowerLevel
    {
        Unknown,
        Idle,
        Light,
        Heavy
    }

    public class SmartAutoTelemetryMessage(
        SmartAutoThermalLevel thermalLevel,
        SmartAutoPowerLevel powerLevel,
        string thermalState,
        string powerLoad,
        string decision,
        string outputState) : IMessage
    {
        public SmartAutoThermalLevel ThermalLevel { get; } = thermalLevel;
        public SmartAutoPowerLevel PowerLevel { get; } = powerLevel;
        public string ThermalState { get; } = thermalState;
        public string PowerLoad { get; } = powerLoad;
        public string Decision { get; } = decision;
        public string OutputState { get; } = outputState;
    }
}
