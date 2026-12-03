using MultiFunPlayer.Common;
using MultiFunPlayer.Script;
using System.Collections.ObjectModel;

namespace MultiFunPlayer.Application;

/// <summary>
/// Deterministic player coordinator. It has no timer or background thread:
/// hosts call <see cref="Tick()"/> from their scheduler, or pass a position to
/// <see cref="Tick(TimeSpan)"/> in tests and event-driven hosts.
/// </summary>
public sealed class HeadlessPlayerEngine : IDisposable
{
    private readonly object _gate = new();
    private readonly ScriptEngine _scripts;
    private readonly IMediaClock _clock;
    private readonly List<IOutputSink> _sinks = [];
    private IOutputSink[] _sinkSnapshot = [];
    private readonly Dictionary<string, AxisConfiguration> _axisConfigurations =
        new(StringComparer.OrdinalIgnoreCase);
    private PlayerState _state = PlayerState.Empty;
    private TimeSpan _position;
    private TimeSpan _clockAnchor;
    private long _revision;
    private long _seekRevision;
    private bool _loopAtEnd;
    private readonly PlaybackSegmentLoop _segmentLoop = new();
    private long _segmentRevision;
    private bool _disposed;
    private IReadOnlyDictionary<string, AxisConfiguration> _configurationSnapshot =
        new ReadOnlyDictionary<string, AxisConfiguration>(new Dictionary<string, AxisConfiguration>());

    public HeadlessPlayerEngine(IMediaClock? clock = null, ScriptEngine? scripts = null)
    {
        _clock = clock ?? new SystemClock();
        _scripts = scripts ?? new ScriptEngine();
        Current = NewSnapshot();
    }

    public event EventHandler<EngineSnapshot>? SnapshotChanged;

    public event EventHandler<OutputSinkError>? SinkFailed;

    public EngineSnapshot Current { get; private set; }

    public PlayerState State => Current.State;

    public TimeSpan Position => Current.Position;

    public TimeSpan Duration => Current.Duration;

    /// <summary>Sample the live media clock without advancing or republishing engine state.</summary>
    public (TimeSpan Position, PlayerState State, long SeekRevision) GetClockSample()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return (_state == PlayerState.Playing ? PositionFromClockLocked() : _position, _state, _seekRevision);
        }
    }

    /// <summary>Sample position and the segment publication gate under the same lock.</summary>
    public (TimeSpan Position, PlayerState State, long SeekRevision, long SegmentRevision, bool SegmentActive, bool OutputAllowed) GetRoutedClockSample()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var position = _state == PlayerState.Playing ? PositionFromClockLocked() : _position;
            return (position, _state, _seekRevision, _segmentRevision, _segmentLoop.IsActive, AllowsOutputLocked(position));
        }
    }

    public bool CanPublishRoutedClockSample(TimeSpan position, PlayerState state, long seekRevision, long segmentRevision, bool wasBounded)
    {
        lock (_gate)
        {
            if (!_segmentLoop.IsActive) return !wasBounded;
            var live = _state == PlayerState.Playing ? PositionFromClockLocked() : _position;
            return wasBounded && seekRevision == _seekRevision && segmentRevision == _segmentRevision && state == _state
                && AllowsOutputLocked(position) && AllowsOutputLocked(live);
        }
    }

    public (double StartSeconds, double EndSeconds)? GetSegmentLoop()
    {
        lock (_gate)
            return _segmentLoop.StartSeconds is { } start && _segmentLoop.EndSeconds is { } end ? (start, end) : null;
    }

    /// <summary>Start a bounded loop on the shared Internal clock and seek to its beginning atomically.</summary>
    public bool TrySetSegmentLoop(double startSeconds, double endSeconds)
    {
        EngineSnapshot snapshot;
        lock (_gate)
        {
            ThrowIfDisposed();
            var duration = _scripts.Duration.TotalSeconds;
            if (!double.IsFinite(startSeconds) || !double.IsFinite(endSeconds) || startSeconds < 0
                || endSeconds <= startSeconds || endSeconds > duration || _state == PlayerState.Empty
                || TimeSpan.FromSeconds(startSeconds) >= TimeSpan.FromSeconds(endSeconds))
                return false;
            var destination = _segmentLoop.Set(startSeconds, endSeconds, duration)!.Value;
            _segmentRevision++;
            SeekLocked(destination);
            snapshot = SetSnapshotLocked();
        }
        Publish(snapshot, startsNewTimeline: true);
        return true;
    }

    public void ClearSegmentLoop()
    {
        lock (_gate)
            ClearSegmentLoopLocked();
    }

    private void ClearSegmentLoopLocked()
    {
        if (_segmentLoop.IsActive) _segmentRevision++;
        _segmentLoop.Clear();
    }

    /// <summary>Let the host loop the shared internal clock at the natural end.</summary>
    public void SetLoopAtEnd(bool enabled) => Volatile.Write(ref _loopAtEnd, enabled);

    /// <summary>Current policies keyed by the script/device axis name.</summary>
    public IReadOnlyDictionary<string, AxisConfiguration> AxisConfigurations
    {
        get
        {
            lock (_gate)
                return _configurationSnapshot;
        }
    }

    public void SetAxisConfiguration(AxisConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var normalized = configuration.Normalize();
        EngineSnapshot snapshot;
        lock (_gate)
        {
            ThrowIfDisposed();
            _axisConfigurations[normalized.Axis] = normalized;
            RefreshConfigurationSnapshot();
            snapshot = SetSnapshotLocked();
        }
        Publish(snapshot);
    }

    public void SetAxisConfigurations(IEnumerable<AxisConfiguration> configurations)
    {
        ArgumentNullException.ThrowIfNull(configurations);
        var normalized = configurations.Select(configuration => configuration.Normalize()).ToArray();
        EngineSnapshot snapshot;
        lock (_gate)
        {
            ThrowIfDisposed();
            _axisConfigurations.Clear();
            foreach (var configuration in normalized)
                _axisConfigurations[configuration.Axis] = configuration;
            RefreshConfigurationSnapshot();
            snapshot = SetSnapshotLocked();
        }
        Publish(snapshot);
    }

    public bool RemoveAxisConfiguration(string axis)
    {
        if (string.IsNullOrWhiteSpace(axis))
            return false;
        EngineSnapshot snapshot;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (!_axisConfigurations.Remove(axis))
                return false;
            RefreshConfigurationSnapshot();
            snapshot = SetSnapshotLocked();
        }
        Publish(snapshot);
        return true;
    }

    public void Load(IScriptResource resource, string axisName = "default", InterpolationType interpolation = InterpolationType.Linear)
    {
        ArgumentNullException.ThrowIfNull(resource);
        Load([new AxisScript(axisName, resource, interpolation)]);
    }

    public void Load(AxisScript track) => Load([track]);

    public void Load(IEnumerable<AxisScript> tracks)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        EngineSnapshot snapshot;
        lock (_gate)
        {
            ThrowIfDisposed();
            _scripts.Load(tracks);
            ClearSegmentLoopLocked();
            _position = TimeSpan.Zero;
            _clockAnchor = _clock.Now;
            _state = _scripts.Tracks.Count == 0 ? PlayerState.Empty : PlayerState.Ready;
            snapshot = SetSnapshotLocked();
        }
        Publish(snapshot, startsNewTimeline: true);
    }

    public void Load(IReadOnlyDictionary<DeviceAxis, IScriptResource> resources, InterpolationType interpolation = InterpolationType.Linear)
    {
        ArgumentNullException.ThrowIfNull(resources);
        EngineSnapshot snapshot;
        lock (_gate)
        {
            ThrowIfDisposed();
            _scripts.Load(resources, interpolation);
            ClearSegmentLoopLocked();
            _position = TimeSpan.Zero;
            _clockAnchor = _clock.Now;
            _state = _scripts.Tracks.Count == 0 ? PlayerState.Empty : PlayerState.Ready;
            snapshot = SetSnapshotLocked();
        }
        Publish(snapshot, startsNewTimeline: true);
    }

    public void Play()
    {
        EngineSnapshot snapshot;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_scripts.Tracks.Count == 0)
                return;
            if (_state is PlayerState.Ready or PlayerState.Paused or PlayerState.Stopped or PlayerState.Completed)
            {
                if (_state == PlayerState.Completed)
                    _position = TimeSpan.Zero;
                _clockAnchor = _clock.Now;
                _state = PlayerState.Playing;
            }
            snapshot = SetSnapshotLocked();
        }
        Publish(snapshot, startsNewTimeline: true);
    }

    public void Pause()
    {
        EngineSnapshot snapshot;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_state == PlayerState.Playing)
            {
                _position = PositionFromClockLocked();
                _clockAnchor = _clock.Now;
                _state = PlayerState.Paused;
            }
            snapshot = SetSnapshotLocked();
        }
        Publish(snapshot, startsNewTimeline: true);
    }

    public void Stop()
    {
        EngineSnapshot snapshot;
        lock (_gate)
        {
            ThrowIfDisposed();
            ClearSegmentLoopLocked();
            if (_scripts.Tracks.Count > 0)
            {
                _position = TimeSpan.Zero;
                _state = PlayerState.Stopped;
                _clockAnchor = _clock.Now;
            }
            snapshot = SetSnapshotLocked();
        }
        Publish(snapshot, startsNewTimeline: true);
    }

    public void Seek(TimeSpan position)
    {
        EngineSnapshot snapshot;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_segmentLoop.IsActive)
            {
                _segmentLoop.OnExplicitSeek(ClampPosition(position).TotalSeconds);
                if (!_segmentLoop.IsActive) _segmentRevision++;
            }
            SeekLocked(position);
            snapshot = SetSnapshotLocked();
        }
        Publish(snapshot, startsNewTimeline: true);
    }

    private void SeekLocked(TimeSpan position)
    {
        _position = ClampPosition(position);
        _seekRevision++;
        if (_state == PlayerState.Completed && _position < _scripts.Duration)
            _state = PlayerState.Paused;
        _clockAnchor = _clock.Now;
    }

    /// <summary>Advance using the injected monotonic clock.</summary>
    public EngineSnapshot Tick()
    {
        EngineSnapshot snapshot;
        var startsNewTimeline = false;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_state != PlayerState.Playing)
                return Current;
            var now = _clock.Now;
            var elapsed = now - _clockAnchor;
            var position = _position + elapsed;
            _clockAnchor = now;
            var wrap = _segmentLoop.Advance(elapsed.TotalSeconds, position.TotalSeconds, _scripts.Duration.TotalSeconds);
            if (wrap is { } destination)
            {
                _position = destination;
                _seekRevision++;
                startsNewTimeline = true;
            }
            else if (_segmentLoop.IsActive)
            {
                // The desktop tests the end boundary at ~100 ms, but no
                // output may be published while that check is pending.
                _position = ClampPosition(position);
            }
            else if (_scripts.Duration > TimeSpan.Zero && position >= _scripts.Duration)
            {
                if (Volatile.Read(ref _loopAtEnd))
                {
                    // Preserve the overshoot rather than accumulating up to one
                    // scheduler tick of error on every loop.
                    _position = TimeSpan.FromTicks(position.Ticks % _scripts.Duration.Ticks);
                    _seekRevision++;
                    startsNewTimeline = true;
                }
                else
                {
                    _position = _scripts.Duration;
                    _state = PlayerState.Completed;
                }
            }
            else
                _position = ClampPosition(position);
            snapshot = SetSnapshotLocked();
        }
        Publish(snapshot, startsNewTimeline);
        return snapshot;
    }

    /// <summary>Advance to an explicit position without relying on wall time.</summary>
    public EngineSnapshot Tick(TimeSpan position)
    {
        EngineSnapshot snapshot;
        lock (_gate)
        {
            ThrowIfDisposed();
            _position = ClampPosition(position);
            if (_state == PlayerState.Playing)
                _clockAnchor = _clock.Now;
            if (_scripts.Duration > TimeSpan.Zero && _position >= _scripts.Duration)
            {
                _position = _scripts.Duration;
                _state = PlayerState.Completed;
            }
            else if (_state == PlayerState.Completed)
                _state = PlayerState.Paused;
            snapshot = SetSnapshotLocked();
        }
        Publish(snapshot);
        return snapshot;
    }

    public IDisposable AddSink(IOutputSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        lock (_gate)
        {
            ThrowIfDisposed();
            _sinks.Add(sink);
            _sinkSnapshot = [.. _sinks];
        }
        return new SinkRegistration(this, sink);
    }

    public OutputFrame Evaluate(TimeSpan position)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return _scripts.Evaluate(ClampPosition(position), _axisConfigurations);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _sinks.Clear();
            _sinkSnapshot = [];
        }
    }

    private EngineSnapshot NewSnapshot()
        => new(_state, _scripts.ScriptName, _position, _scripts.Duration,
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase), _revision);

    private void RefreshConfigurationSnapshot()
        => _configurationSnapshot = new ReadOnlyDictionary<string, AxisConfiguration>(
            new Dictionary<string, AxisConfiguration>(_axisConfigurations, StringComparer.OrdinalIgnoreCase));

    private EngineSnapshot SetSnapshotLocked()
    {
        var frame = _scripts.Evaluate(_position, _axisConfigurations);
        Current = new EngineSnapshot(_state, _scripts.ScriptName, frame.Position,
            _scripts.Duration, frame.Values, ++_revision) { SeekRevision = _seekRevision };
        return Current;
    }

    private TimeSpan PositionFromClockLocked()
        => ClampPosition(_position + (_clock.Now - _clockAnchor));

    private TimeSpan ClampPosition(TimeSpan position)
    {
        if (position < TimeSpan.Zero)
            return TimeSpan.Zero;
        if (_scripts.Duration > TimeSpan.Zero && position > _scripts.Duration)
            return _scripts.Duration;
        return position;
    }

    private bool AllowsOutputLocked(TimeSpan position)
        => !_segmentLoop.IsActive || (position >= TimeSpan.FromSeconds(_segmentLoop.StartSeconds!.Value)
            && position < TimeSpan.FromSeconds(_segmentLoop.EndSeconds!.Value));

    public bool CanPublishSnapshot(EngineSnapshot snapshot)
    {
        lock (_gate)
            return CanPublishSnapshotLocked(snapshot);
    }

    private bool CanPublishSnapshotLocked(EngineSnapshot snapshot)
        => !_segmentLoop.IsActive || (snapshot.SeekRevision == _seekRevision && snapshot.State == _state
            && AllowsOutputLocked(snapshot.Position)
            && AllowsOutputLocked(_state == PlayerState.Playing ? PositionFromClockLocked() : _position));

    private void Publish(EngineSnapshot snapshot, bool startsNewTimeline = false)
    {
        OutputFrame frame = new(snapshot.Position, snapshot.Values) { StartsNewTimeline = startsNewTimeline };
        IOutputSink[] sinks;
        lock (_gate)
            sinks = CanPublishSnapshotLocked(snapshot) ? _sinkSnapshot : [];

        foreach (var sink in sinks)
        {
            try
            {
                sink.Publish(frame);
            }
            catch (Exception exception)
            {
                RaiseSinkFailed(new OutputSinkError(sink, frame, exception));
            }
        }

        var handlers = SnapshotChanged;
        handlers?.Invoke(this, snapshot);
    }

    private void RaiseSinkFailed(OutputSinkError error)
    {
        var handlers = SinkFailed;
        if (handlers is not null)
            foreach (EventHandler<OutputSinkError> handler in handlers.GetInvocationList())
                handler(this, error);
    }

    private void RemoveSink(IOutputSink sink)
    {
        lock (_gate)
        {
            _sinks.Remove(sink);
            _sinkSnapshot = [.. _sinks];
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(HeadlessPlayerEngine));
    }

    private sealed class SinkRegistration(HeadlessPlayerEngine owner, IOutputSink sink) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.RemoveSink(sink);
        }
    }
}
