using Microsoft.Extensions.Logging.Abstractions;
using MultiFunPlayer.Application;
using MultiFunPlayer.Common;
using MultiFunPlayer.Infrastructure.Storage;

namespace MultiFunPlayer.Server.Tests;

[Collection("Server environment")]
public sealed class ScriptAxisAssemblyTests
{
    [Fact]
    public void Sidecar_updates_invalidate_its_group_but_not_unrelated_groups()
    {
        var root = Directory.CreateTempSubdirectory("mfp-script-group-");
        try
        {
            var catalog = new ScriptCatalog(root.FullName);
            var evaluator = new RuntimeScriptEvaluator(catalog, NullLogger<RuntimeScriptEvaluator>.Instance);
            string Single(int pos) => $$"""{"actions":[{"at":0,"pos":{{pos}}},{"at":1000,"pos":{{pos}}}]}""";
            void Write(string id, string content) => Assert.True(catalog.TryWrite(id, content, true, out _, out _, out _));
            IReadOnlyDictionary<string, KeyframeCollection> Read(string id)
            {
                Assert.True(evaluator.TryGetTracks(id, out var tracks));
                return tracks;
            }
            Write("group.funscript", Single(30));
            Write("group.roll.funscript", Single(50));
            Write("unrelated.funscript", Single(20));
            Assert.Equal(.50, Read("group.funscript")["R1"][0].Value, 8);
            var unrelated = Read("unrelated.funscript")["L0"];
            Write("group.roll.funscript", Single(82));
            evaluator.Invalidate("group.roll.funscript");
            Assert.Equal(.82, Read("group.funscript")["R1"][0].Value, 8);
            Assert.Same(unrelated, Read("unrelated.funscript")["L0"]);
            Write("group.funscript", """{"actions":[{"at":0,"pos":30}],"axes":[{"id":"R2","actions":[{"at":0,"pos":73}]}]}""");
            evaluator.Invalidate("group.funscript");
            var multi = Read("group.roll.funscript");
            Assert.Equal(["L0", "R2"], multi.Keys.Order().ToArray());
            Assert.Equal(.73, multi["R2"][0].Value, 8);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Link_priority_round_trips_and_failed_graph_updates_do_not_write()
    {
        var root = Directory.CreateTempSubdirectory("mfp-axis-links-");
        try
        {
            var storage = new StorageOptions { ConfigRoot = root.FullName };
            using var engine = new HeadlessPlayerEngine();
            await using (var registry = new DeviceAxisRegistry(storage, engine, NullLogger<DeviceAxisRegistry>.Instance))
            {
                await registry.StartAsync(default);
                var added = await registry.UpsertAsync("L1", new(null, LinkAxis: " l0 ", LinkHasPriority: true));
                Assert.Equal(DeviceAxisOperationStatus.Success, added.Status);
                Assert.Equal("L0", added.Axis!.LinkAxis);
                var file = Path.Combine(root.FullName, "device-axis-settings.json");
                var before = await File.ReadAllTextAsync(file);
                Assert.Equal(DeviceAxisOperationStatus.Invalid,
                    (await registry.UpsertAsync("L0", new(null, LinkAxis: "L1"))).Status);
                Assert.Equal(DeviceAxisOperationStatus.Invalid,
                    (await registry.UpsertAsync("L2", new(null, LinkAxis: "unknown"))).Status);
                var complete = registry.List().Select(axis => new DeviceAxisRequest(axis.Axis,
                    LinkAxis: axis.Axis == "L0" ? "L1" : null)).ToArray();
                Assert.Equal(DeviceAxisOperationStatus.Invalid, (await registry.ReplaceAsync(new(complete))).Status);
                Assert.Equal(before, await File.ReadAllTextAsync(file));
                Assert.Null(registry.List().Single(axis => axis.Axis == "L0").LinkAxis);
            }
            using var restartedEngine = new HeadlessPlayerEngine();
            await using var restarted = new DeviceAxisRegistry(storage, restartedEngine, NullLogger<DeviceAxisRegistry>.Instance);
            await restarted.StartAsync(default);
            var stored = restarted.List().Single(axis => axis.Axis == "L1");
            Assert.Equal("L0", stored.LinkAxis);
            Assert.True(stored.LinkHasPriority);
            Assert.Null((await restarted.UpsertAsync("L1", new(null, LinkAxis: "", LinkHasPriority: false))).Axis!.LinkAxis);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Legacy_invalid_links_are_cleared_without_discarding_calibration()
    {
        var root = Directory.CreateTempSubdirectory("mfp-legacy-axis-links-");
        try
        {
            var storage = new StorageOptions { ConfigRoot = root.FullName };
            var path = Path.Combine(root.FullName, "device-axis-settings.json");
            await File.WriteAllTextAsync(path, """
                { "schemaVersion": 3, "axes": [
                    { "axis": "L1", "minimum": 0.2, "maximum": 0.8, "interpolation": "Linear", "limitMinimum": 0, "limitMaximum": 1, "linkAxis": "L2" },
                    { "axis": "L2", "minimum": 0.3, "maximum": 0.7, "interpolation": "Pchip", "limitMinimum": 0, "limitMaximum": 1, "linkAxis": "L1" }
                ] }
                """);
            using var engine = new HeadlessPlayerEngine();
            await using var registry = new DeviceAxisRegistry(storage, engine, NullLogger<DeviceAxisRegistry>.Instance);
            await registry.StartAsync(default);
            var axes = registry.List().ToDictionary(axis => axis.Axis);
            Assert.Equal(.2, axes["L1"].Minimum);
            Assert.Equal(.7, axes["L2"].Maximum);
            Assert.Equal("Linear", axes["L1"].Interpolation);
            Assert.Equal("Pchip", axes["L2"].Interpolation);
            Assert.Single(new[] { axes["L1"].LinkAxis, axes["L2"].LinkAxis }.Where(link => link is not null));
        }
        finally { root.Delete(recursive: true); }
    }

}
