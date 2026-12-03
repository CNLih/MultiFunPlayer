// WPF-only metadata and settings storage are not part of DeviceAxis formatting.
namespace MultiFunPlayer.Settings.Converters
{
    internal sealed class DeviceAxisTypeConverter : System.ComponentModel.TypeConverter { }
}

namespace MultiFunPlayer.Common
{
    internal sealed class DeviceSettings
    {
        public int OutputPrecision { get; set; }
        public List<DeviceAxisSettings> Axes { get; set; } = [];
    }

    internal sealed class DeviceAxisSettings
    {
        public string Name { get; set; } = "";
        public double DefaultValue { get; set; }
        public string FriendlyName { get; set; } = "";
        public IReadOnlyList<string> FunscriptNames { get; set; } = [];
        public bool Enabled { get; set; } = true;
    }
}
