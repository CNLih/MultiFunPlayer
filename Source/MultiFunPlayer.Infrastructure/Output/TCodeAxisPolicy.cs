using System.Collections.ObjectModel;
using MultiFunPlayer.Application;

namespace MultiFunPlayer.Infrastructure.Output;

public sealed record TCodeAxisSettings(bool Enabled = true, double Minimum = 0, double Maximum = 1);

/// <summary>Independent, final mechanical range and enabled axes for one TCode target.</summary>
public sealed class TCodeAxisPolicy
{
    public IReadOnlyDictionary<string, TCodeAxisSettings> Axes { get; }

    public TCodeAxisPolicy(IReadOnlyDictionary<string, TCodeAxisSettings>? axes)
    {
        var entries = new Dictionary<string, TCodeAxisSettings>(StringComparer.OrdinalIgnoreCase);
        foreach (var (axis, settings) in axes ?? entries)
        {
            if (axis.Length != 2 || axis[0] is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z')
                || !char.IsAsciiDigit(axis[1]) || !entries.TryAdd(axis.ToUpperInvariant(), settings))
                throw new ArgumentException($"Invalid or duplicate TCode axis '{axis}'.", nameof(axes));
            if (settings is null || !double.IsFinite(settings.Minimum) || !double.IsFinite(settings.Maximum)
                || settings.Minimum < 0 || settings.Minimum > settings.Maximum || settings.Maximum > 1)
                throw new ArgumentException($"TCode axis '{axis}' requires 0 <= minimum <= maximum <= 1.", nameof(axes));
        }
        Axes = new ReadOnlyDictionary<string, TCodeAxisSettings>(entries);
    }

    public OutputFrame Apply(OutputFrame frame)
    {
        if (Axes.Count == 0)
            return frame;
        var mapped = new Dictionary<string, double>(frame.Values.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (axis, value) in frame.Values)
        {
            if (!Axes.TryGetValue(axis, out var settings))
                mapped[axis] = value;
            else if (settings.Enabled && double.IsFinite(value))
                mapped[axis] = settings.Minimum + Math.Clamp(value, 0, 1) * (settings.Maximum - settings.Minimum);
        }
        return frame with { Values = mapped };
    }
}
