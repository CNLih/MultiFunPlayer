using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MultiFunPlayer.Application;
using MultiFunPlayer.Common;
using MultiFunPlayer.Infrastructure.Storage;

namespace MultiFunPlayer.Server.Tests;

[Collection("Server environment")]
public sealed class RandomAxisAssociationTests
{
    [Fact]
    public async Task DesktopProfileLinksRotationAxesToStrokeAndKeepsTheLinkAcrossSave()
    {
        DeviceAxis.InitializeDefaults();
        var directory = Directory.CreateTempSubdirectory("mfp-random-axis-");
        try
        {
            using var engine = new HeadlessPlayerEngine();
            var registry = new DeviceAxisRegistry(new StorageOptions { ConfigRoot = directory.FullName },
                engine, NullLogger<DeviceAxisRegistry>.Instance);
            var created = registry.List().Single(axis => axis.Axis == "R0");
            Assert.Equal("Random", created.MotionProvider);
            Assert.Equal(true, created.MotionProviderWithoutScript);
            Assert.Equal("L0", created.MotionProviderWithAxis);
            Assert.Equal(PlaybackAxisOptions.Desktop(DeviceAxis.Parse("R0")).MotionSeed, created.MotionSeed);
            Assert.Null(registry.List().Single(axis => axis.Axis == "L0").MotionProvider);

            var mechanical = registry.List().Select(axis => new DeviceAxisRequest(
                axis.Axis, axis.Minimum, axis.Maximum, axis.Inverted, axis.Interpolation,
                axis.LimitEnabled, axis.LimitMinimum, axis.LimitMaximum, axis.MaximumTravel)).ToArray();
            var replaced = await registry.ReplaceAsync(new DeviceAxesRequest(mechanical));
            Assert.Equal(DeviceAxisOperationStatus.Success, replaced.Status);
            var kept = registry.List().Single(axis => axis.Axis == "R0");
            Assert.Equal("Random", kept.MotionProvider);
            Assert.Equal(true, kept.MotionProviderWithoutScript);
            Assert.Equal("L0", kept.MotionProviderWithAxis);

            await registry.DisposeAsync();

            using var reloadedEngine = new HeadlessPlayerEngine();
            var reloaded = new DeviceAxisRegistry(new StorageOptions { ConfigRoot = directory.FullName },
                reloadedEngine, NullLogger<DeviceAxisRegistry>.Instance);
            await reloaded.StartAsync(CancellationToken.None);
            var loaded = reloaded.List().Single(axis => axis.Axis == "R0");
            Assert.Equal("Random", loaded.MotionProvider);
            Assert.Equal(true, loaded.MotionProviderWithoutScript);
            Assert.Equal("L0", loaded.MotionProviderWithAxis);
            Assert.Equal(created.MotionSeed, loaded.MotionSeed);

            var session = new PlaybackSession { Sync = new PlaybackSyncOptions(SyncOnScriptStart: false) };
            var tracks = new Dictionary<string, KeyframeCollection>
            {
                ["L0"] = new KeyframeCollection([new(0, 0.2), new(1, 0.8)])
            };
            var first = session.Step(0, 0.05, true, tracks, reloadedEngine.AxisConfigurations);
            var second = session.Step(0.05, 0.05, true, tracks, reloadedEngine.AxisConfigurations);
            Assert.Null(first["R0"].Value);
            Assert.NotNull(second["R0"].Value);
            await reloaded.DisposeAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void PortableProfileDoesNotCreateRandomRotationAxes()
    {
        DeviceAxis.InitializeDefaults();
        var directory = Directory.CreateTempSubdirectory("mfp-random-axis-portable-");
        try
        {
            using var engine = new HeadlessPlayerEngine();
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["MFP_PLAYBACK_PROFILE"] = "portable" })
                .Build();
            var registry = new DeviceAxisRegistry(new StorageOptions { ConfigRoot = directory.FullName },
                engine, NullLogger<DeviceAxisRegistry>.Instance, configuration);
            var rotation = registry.List().Single(axis => axis.Axis == "R1");
            Assert.Null(rotation.MotionProvider);
            Assert.Equal(false, rotation.MotionProviderWithoutScript);
            Assert.Null(rotation.MotionProviderWithAxis);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
