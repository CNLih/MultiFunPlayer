namespace MultiFunPlayer.Application;

/// <summary>
/// Desktop segment-loop decisions, separate from media transport and output scheduling.
/// Calls return seek intent; their caller owns clock identity, acknowledgement and output fencing.
/// </summary>
public sealed class PlaybackSegmentLoop
{
    private const double CheckIntervalSeconds = 1d / 10d;
    private double _elapsed;

    public double? StartSeconds { get; private set; }
    public double? EndSeconds { get; private set; }
    public bool IsActive => StartSeconds.HasValue && EndSeconds.HasValue;

    public void Clear() => (StartSeconds, EndSeconds) = (null, null);

    public TimeSpan? Set(double startSeconds, double endSeconds, double durationSeconds)
    {
        Clear();
        SetStart(startSeconds, durationSeconds);
        return SetEnd(endSeconds, durationSeconds);
    }

    public TimeSpan? SetStart(double? positionSeconds, double durationSeconds)
    {
        if (positionSeconds >= EndSeconds)
            EndSeconds = null;
        StartSeconds = FiniteOrNull(positionSeconds);
        return Destination(durationSeconds);
    }

    public TimeSpan? SetEnd(double? positionSeconds, double durationSeconds)
    {
        if (positionSeconds <= StartSeconds)
            StartSeconds = null;
        EndSeconds = FiniteOrNull(positionSeconds);
        return Destination(durationSeconds);
    }

    // Apply only to explicit/discontinuous seeks, not ordinary clock samples
    // (and not to the transport's acknowledgement of an automatic wrap).
    public void OnExplicitSeek(double positionSeconds)
    {
        if (IsOutsideSeekTolerance(positionSeconds)) Clear();
    }

    public bool IsOutsideSeekTolerance(double positionSeconds)
        => positionSeconds <= StartSeconds - 1 || positionSeconds >= EndSeconds + 1;

    public TimeSpan? Advance(double elapsedSeconds, double positionSeconds, double durationSeconds)
    {
        if (!double.IsFinite(elapsedSeconds) || elapsedSeconds < 0)
            return null;

        // The source discards excess rather than subtracting the interval. Keep
        // that polling phase even on ticks without a configured segment.
        _elapsed += elapsedSeconds;
        if (_elapsed < CheckIntervalSeconds)
            return null;
        _elapsed = 0;
        return double.IsFinite(positionSeconds) && positionSeconds >= EndSeconds ? Destination(durationSeconds) : null;
    }

    private TimeSpan? Destination(double durationSeconds)
        => IsActive && double.IsFinite(durationSeconds) && durationSeconds >= 0
            && durationSeconds <= TimeSpan.MaxValue.TotalSeconds
            ? TimeSpan.FromSeconds(Math.Clamp(StartSeconds!.Value, 0, durationSeconds)) : null;

    private static double? FiniteOrNull(double? value) => value is { } number && double.IsFinite(number) ? number : null;
}
