using MultiFunPlayer.Common;

namespace MultiFunPlayer.Application.Tests;

public sealed partial class PlaybackSessionTests
{
    [Fact]
    public void InsideScript_RespectsPerAxisOffsetScaleAndInversion()
    {
        DeviceAxis.InitializeDefaults();
        var keyframes = new KeyframeCollection([new(0, 0), new(1, 1)]);
        var session = new PlaybackSession { Sync = new PlaybackSyncOptions(SyncOnScriptStart: false) };
        var configuration = new AxisConfiguration("L0", Interpolation: InterpolationType.Linear)
        {
            Playback = new PlaybackAxisOptions(ScriptScale: 0.5, TimeOffsetSeconds: 0.25, ScriptInvert: true,
                AutoHomeEnabled: false)
        };
        var samples = session.Step(0.75, 0.05, true,
            new Dictionary<string, KeyframeCollection> { ["L0"] = keyframes },
            new Dictionary<string, AxisConfiguration> { ["L0"] = configuration });

        // Media 0.75s with +0.25s axis offset samples the script at 0.5.
        // Scale 0.5 around the 0.5 default yields 0.5, then script inversion yields 0.5.
        Assert.Equal(0.5, samples["L0"].Value!.Value, precision: 6);
        Assert.True(samples["L0"].InsideScript);
        Assert.False(samples["L0"].AutoHomeActive);
    }

    [Fact]
    public void BeforeScript_AutoHomeDoesNotBecomeZero()
    {
        DeviceAxis.InitializeDefaults();
        var keyframes = new KeyframeCollection([new(2, 0.2), new(3, 0.8)]);
        var session = new PlaybackSession { Sync = new PlaybackSyncOptions(SyncOnScriptStart: false) };
        var configuration = new AxisConfiguration("L0", Interpolation: InterpolationType.Linear)
        {
            Playback = PlaybackAxisOptions.Desktop(DeviceAxis.Parse("L0"))
        };
        PlaybackSample sample = null!;
        for (var step = 0; step < 20; step++)
            sample = session.Step(0.1, 0.05, true,
                new Dictionary<string, KeyframeCollection> { ["L0"] = keyframes },
                new Dictionary<string, AxisConfiguration> { ["L0"] = configuration })["L0"];

        Assert.False(sample.InsideScript);
        Assert.True(sample.Value is null || sample.Value > 0);
    }

    [Fact]
    public void SpeedLimit_CapsStepByConfiguredUnits()
    {
        DeviceAxis.InitializeDefaults();
        var keyframes = new KeyframeCollection([new(0, 0), new(1, 1)]);
        var session = new PlaybackSession
        {
            Sync = new PlaybackSyncOptions(SyncOnScriptStart: false, SyncOnScriptEnd: false)
        };
        var configuration = new AxisConfiguration("L0", Interpolation: InterpolationType.Linear)
        {
            Playback = new PlaybackAxisOptions(AutoHomeEnabled: false, SpeedLimitEnabled: true,
                SpeedLimitUnitsPerSecond: 1)
        };
        var first = session.Step(0, 0.05, true,
            new Dictionary<string, KeyframeCollection> { ["L0"] = keyframes },
            new Dictionary<string, AxisConfiguration> { ["L0"] = configuration })["L0"];
        var second = session.Step(0.1, 0.05, true,
            new Dictionary<string, KeyframeCollection> { ["L0"] = keyframes },
            new Dictionary<string, AxisConfiguration> { ["L0"] = configuration })["L0"];

        Assert.Equal(0, first.Value!.Value, precision: 6);
        Assert.True(second.SpeedLimited);
        Assert.InRange(second.Value!.Value, 0.04, 0.06);
    }

    [Fact]
    public void Sync_BlendsTowardTheNewScriptValue()
    {
        DeviceAxis.InitializeDefaults();
        var keyframes = new KeyframeCollection([new(0, 0), new(2, 1)]);
        var session = new PlaybackSession
        {
            Sync = new PlaybackSyncOptions(DurationSeconds: 4, SyncOnScriptStart: false)
        };
        var configuration = new AxisConfiguration("L0", Interpolation: InterpolationType.Linear)
        {
            Playback = new PlaybackAxisOptions(AutoHomeEnabled: false)
        };
        var tracks = new Dictionary<string, KeyframeCollection> { ["L0"] = keyframes };
        var axes = new Dictionary<string, AxisConfiguration> { ["L0"] = configuration };
        session.Step(0, 0.05, true, tracks, axes);
        session.NotifySeek();
        var blended = session.Step(1, 0.05, true, tracks, axes)["L0"];

        Assert.True(blended.SyncActive);
        Assert.True(blended.Value < 0.5);
    }

    [Fact]
    public void OutputRateAllowsDesktop100HzWithoutA20HzCeiling()
    {
        Assert.Equal(100, PlaybackRates.DefaultHz);
        Assert.True(PlaybackRates.MaximumHz >= 100);
        Assert.InRange(100, PlaybackRates.MinimumHz, PlaybackRates.MaximumHz);
    }

    [Fact]
    public void RandomMotion_MatchesCoreOpenSimplexAndNotTheSinePlaceholder()
    {
        DeviceAxis.InitializeDefaults();
        const long seed = 42;
        const double delta = 0.05;
        const double speed = 0.3;
        var noise = new OpenSimplex(seed);
        var time = 0.0;
        var session = new PlaybackSession { Sync = new PlaybackSyncOptions(SyncOnScriptStart: false) };
        var configuration = new AxisConfiguration("R0")
        {
            Playback = new PlaybackAxisOptions(
                AutoHomeEnabled: false,
                MotionProvider: "Random",
                MotionProviderWithoutScript: true,
                MotionProviderSpeedLimitWithAxis: false,
                MotionSeed: seed,
                MotionSpeed: speed)
        };
        var axes = new Dictionary<string, AxisConfiguration> { ["R0"] = configuration };
        var tracks = new Dictionary<string, KeyframeCollection>();
        var differedFromSine = false;
        for (var step = 0; step < 8; step++)
        {
            var expected = MathUtils.Clamp01(MathUtils.Map(noise.Calculate2D(time, time, 1, 1, 1), -1, 1, 0, 1));
            var sineTime = (step + 1) * speed * delta;
            var sine = MathUtils.Clamp01(0.5 + 0.5 * Math.Sin((sineTime + seed) * (Math.PI * 2)));
            time += speed * delta;
            var actual = session.Step(step * delta, delta, true, tracks, axes)["R0"].Value;
            Assert.NotNull(actual);
            Assert.Equal(expected, actual.Value, precision: 9);
            differedFromSine |= Math.Abs(actual.Value - sine) > 1e-6;
        }

        Assert.True(differedFromSine);
    }

    [Fact]
    public void DesktopRotation_WaitsForLinkedStrokeAxisBeforeAdvancingNoise()
    {
        DeviceAxis.InitializeDefaults();
        var session = new PlaybackSession { Sync = new PlaybackSyncOptions(SyncOnScriptStart: false) };
        var stroke = new KeyframeCollection([new(0, 0.2), new(1, 0.8)]);
        var axes = new Dictionary<string, AxisConfiguration>
        {
            ["L0"] = new("L0", Interpolation: InterpolationType.Linear)
            {
                Playback = new PlaybackAxisOptions(AutoHomeEnabled: false)
            },
            ["R0"] = new("R0")
            {
                Playback = PlaybackAxisOptions.Desktop(DeviceAxis.Parse("R0")) with
                {
                    AutoHomeEnabled = false,
                    MotionProviderSpeedLimitWithAxis = false
                }
            }
        };
        var tracks = new Dictionary<string, KeyframeCollection> { ["L0"] = stroke };
        var first = session.Step(0, 0.05, true, tracks, axes);
        var second = session.Step(0.05, 0.05, true, tracks, axes);

        Assert.Null(first["R0"].Value);
        Assert.NotNull(second["R0"].Value);
        var noise = new OpenSimplex(PlaybackAxisOptions.Desktop(DeviceAxis.Parse("R0")).MotionSeed);
        var expected = MathUtils.Clamp01(MathUtils.Map(noise.Calculate2D(0, 0, 1, 1, 1), -1, 1, 0, 1));
        Assert.Equal(expected, second["R0"].Value!.Value, precision: 9);
    }

    [Theory]
    [InlineData("L0", "R0")]
    [InlineData("R0", "L0")]
    public void LinkedMotionLimitUsesPreviousCompletedSpeedForEitherAxisOrder(string linked, string controlled)
    {
        DeviceAxis.InitializeDefaults();
        var session = new PlaybackSession { Sync = new(DurationSeconds: 0) };
        var tracks = new Dictionary<string, KeyframeCollection>
        {
            [linked] = [new(0, .2), new(.1, .25), new(1, .25)]
        };
        var axes = new Dictionary<string, AxisConfiguration>
        {
            [linked] = new(linked, Interpolation: InterpolationType.Linear),
            [controlled] = new(controlled)
            {
                Playback = new(MotionProvider: "Pattern", MotionProviderWithoutScript: true,
                    MotionPattern: "Saw", MotionSpeed: 4, MotionProviderWithAxis: linked)
            }
        };
        Assert.Null(session.Step(0, .1, true, tracks, axes)[controlled].Value);
        Assert.Equal(0, session.Step(.1, .1, true, tracks, axes)[controlled].Value);
        // The linked axis has just become stationary. Its preceding completed
        // .5 units/s still permits a .05 move during this tick.
        Assert.Equal(.05, session.Step(.2, .1, true, tracks, axes)[controlled].Value!.Value, precision: 10);
        Assert.Equal(.05, session.Step(.2, .1, false, tracks, axes)[controlled].Value!.Value, precision: 10);
    }

    [Fact]
    public void PatternMotion_MatchesDesktopTriangleAtTheOrigin()
    {
        DeviceAxis.InitializeDefaults();
        var session = new PlaybackSession { Sync = new PlaybackSyncOptions(SyncOnScriptStart: false) };
        var configuration = new AxisConfiguration("L1")
        {
            Playback = new PlaybackAxisOptions(
                AutoHomeEnabled: false,
                MotionProvider: "Pattern",
                MotionProviderWithoutScript: true,
                MotionProviderSpeedLimitWithAxis: false,
                MotionPattern: "Triangle",
                MotionSpeed: 1)
        };
        var axes = new Dictionary<string, AxisConfiguration> { ["L1"] = configuration };
        var tracks = new Dictionary<string, KeyframeCollection>();
        var first = session.Step(0, 0.05, true, tracks, axes)["L1"].Value;
        Assert.Equal(0.5, first!.Value, precision: 9);
    }

    [Fact]
    public void CustomCurve_InterpolatesPointsAndStopsWhenLoopingIsOff()
    {
        DeviceAxis.InitializeDefaults();
        var session = new PlaybackSession { Sync = new PlaybackSyncOptions(SyncOnScriptStart: false, DurationSeconds: 0) };
        var configuration = new AxisConfiguration("L1")
        {
            Playback = new PlaybackAxisOptions(
                AutoHomeEnabled: false,
                MotionProvider: "Custom Curve",
                MotionProviderWithoutScript: true,
                MotionProviderSpeedLimitWithAxis: false,
                MotionSpeed: 1,
                MotionCurveDuration: 1,
                MotionCurveLooping: false,
                MotionCurveSyncOnEnd: false,
                MotionCurveInterpolation: InterpolationType.Linear,
                MotionCurvePoints: [new MotionCurvePoint(0, 0), new MotionCurvePoint(1, 1)])
        };
        var axes = new Dictionary<string, AxisConfiguration> { ["L1"] = configuration };
        var tracks = new Dictionary<string, KeyframeCollection>();
        var first = session.Step(0, 0.25, true, tracks, axes)["L1"].Value;
        var second = session.Step(0.25, 0.25, true, tracks, axes)["L1"].Value;
        Assert.Equal(0, first!.Value, precision: 6);
        Assert.Equal(0.25, second!.Value, precision: 6);
    }

    [Fact]
    public void LoopingScript_RepeatsTheSuppliedKeyframes()
    {
        DeviceAxis.InitializeDefaults();
        var session = new PlaybackSession { Sync = new PlaybackSyncOptions(SyncOnScriptStart: false) };
        var configuration = new AxisConfiguration("L1")
        {
            Playback = new PlaybackAxisOptions(
                AutoHomeEnabled: false,
                MotionProvider: "Looping Script",
                MotionProviderWithoutScript: true,
                MotionProviderSpeedLimitWithAxis: false,
                MotionSpeed: 1,
                MotionLoopInterpolation: InterpolationType.Linear,
                MotionLoopKeyframes: new KeyframeCollection([new(0, 0), new(1, 1)]))
        };
        var axes = new Dictionary<string, AxisConfiguration> { ["L1"] = configuration };
        var tracks = new Dictionary<string, KeyframeCollection>();
        var first = session.Step(0, 0.25, true, tracks, axes)["L1"].Value;
        var second = session.Step(0.25, 0.25, true, tracks, axes)["L1"].Value;
        Assert.Equal(0, first!.Value, precision: 6);
        Assert.Equal(0.25, second!.Value, precision: 6);
    }

}
