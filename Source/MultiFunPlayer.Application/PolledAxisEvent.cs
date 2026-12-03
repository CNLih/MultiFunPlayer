using MultiFunPlayer.Common;

namespace MultiFunPlayer.Application;

public enum PolledAxisEventKind { Script, SpeedLimitedScript, AutoHome }

/// <summary>
/// An original-style event before target calibration and encoding. A missing
/// target marks a non-command; a target with no duration is preserved as a
/// distinct first-keyframe boundary, not converted to a fixed tick.
/// </summary>
public readonly record struct PolledAxisEvent(string Axis, PolledAxisEventKind Kind,
    double? TargetValue, double? DurationSeconds)
{
    internal static PolledAxisEvent Script(string axis, Keyframe? from, Keyframe? to, double? speedLimit)
    {
        var kind = speedLimit.HasValue ? PolledAxisEventKind.SpeedLimitedScript : PolledAxisEventKind.Script;
        var target = to?.Value;
        var duration = to?.Position - from?.Position;
        if (speedLimit is { } limit && from is { } first && target is { } last && duration is { } elapsed)
        {
            var step = last - first.Value;
            if (double.IsFinite(step) && Math.Abs(step / elapsed) >= limit)
                target = MathUtils.Clamp01(first.Value + limit * elapsed * Math.Sign(step));
        }
        return new(axis, kind, Finite(target), Finite(duration));
    }

    private static double? Finite(double? value) => value is { } x && double.IsFinite(x) ? x : null;
}
