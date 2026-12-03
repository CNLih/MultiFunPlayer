using System.Globalization;
using System.Text;
using MultiFunPlayer.Application;
using MultiFunPlayer.Common;

namespace MultiFunPlayer.Infrastructure.Output;

public sealed record TCodeFormattingOptions
{
    // Null preserves the initialized device profile (and the historical
    // three-digit fallback for unknown/uninitialized axes).
    public int? OutputPrecision { get; init; }
    public bool IncludeTrailingNewline { get; init; } = true;
    public bool OffloadElapsedTime { get; init; } = false;
    public double? IntervalMilliseconds { get; init; } = null;

    public void Validate()
    {
        if (OutputPrecision is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(OutputPrecision));
    }
}

/// <summary>Converts normalized engine values to the TCode command representation.</summary>
public static class TCodeFormatter
{
    private static readonly string[] ExplicitFormats = Enumerable.Range(0, 9).Select(digits => new string('0', digits)).ToArray();

    public static string Format(OutputFrame frame, TCodeFormattingOptions? options = null, double? intervalMilliseconds = null)
    {
        ArgumentNullException.ThrowIfNull(frame);
        options ??= new TCodeFormattingOptions();
        options.Validate();

        var effectiveInterval = intervalMilliseconds ?? frame.IntervalMilliseconds ?? options.IntervalMilliseconds;
        var interval = !options.OffloadElapsedTime && effectiveInterval > 0 ? effectiveInterval : null;
        var precision = options.OutputPrecision;
        string FormatValue(string name, double value) => precision is { } digits
            ? FormatExplicitAxis(name, value, digits, interval)
            : FormatAxis(name, value, 3, interval);

        // DeviceAxis owns the canonical format once the host has initialized its
        // device profile. The fallback keeps the headless host usable before that.
        if (!DeviceAxis.All.IsDefaultOrEmpty)
        {
            var known = new List<KeyValuePair<DeviceAxis, double>>();
            var unknown = new List<(string Name, double Value)>();
            foreach (var (name, value) in frame.Values)
            {
                var normalized = Normalize(value);
                if (DeviceAxis.TryParse(name, out var axis))
                    known.Add(new(axis, normalized));
                else
                    unknown.Add((name, normalized));
            }

            var parts = new List<string>(known.Count + unknown.Count);
            if (known.Count > 0)
            {
                if (precision.HasValue)
                    parts.AddRange(known.Select(x => FormatValue(x.Key.Name, x.Value)));
                else
                {
                    var formatted = interval is { } elapsed
                        ? DeviceAxis.ToString(known, elapsed)
                        : DeviceAxis.ToString(known);
                    parts.AddRange(formatted.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries));
                }
            }
            parts.AddRange(unknown.Select(x => FormatValue(x.Name, x.Value)));
            return Finish(string.Join(' ', parts), options.IncludeTrailingNewline);
        }

        return Finish(string.Join(' ', frame.Values.Select(x => FormatValue(x.Key, Normalize(x.Value)))),
            options.IncludeTrailingNewline);
    }

    private static double Normalize(double value) => double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;

    private static string FormatExplicitAxis(string name, double value, int digits, double? interval)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("An axis name is required.", nameof(name));
        // Use the same custom numeric formatting as the original DeviceAxis;
        // pre-rounding the floating-point value can differ at decimal boundaries.
        var scaled = value * (Math.Pow(10, digits) - 1);
        var command = name + scaled.ToString(ExplicitFormats[digits], CultureInfo.InvariantCulture);
        return interval is { } elapsed ? command + $"I{(int)Math.Floor(elapsed + 0.75)}" : command;
    }

    private static string FormatAxis(string name, double value, int precision, double? interval = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("An axis name is required.", nameof(name));
        var maximum = (int)Math.Pow(10, precision) - 1;
        var output = (int)Math.Round(value * maximum, MidpointRounding.AwayFromZero);
        var command = string.Create(CultureInfo.InvariantCulture, $"{name}{output.ToString("D" + precision.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)}");
        if (interval.HasValue && interval.Value > 0)
            command += $"I{(int)Math.Floor(interval.Value + 0.75)}";
        return command;
    }

    private static string Finish(string command, bool newline) => newline ? command + "\n" : command;
}
