using Microsoft.Extensions.Logging.Abstractions;
using MultiFunPlayer.Common;

namespace MultiFunPlayer.Server.Tests;

public sealed class PlaybackParityTests
{
    [Fact]
    public void OverlappingScriptRootsDoNotDuplicateTheSameFile()
    {
        var root = Directory.CreateTempSubdirectory("mfp-overlap-");
        try
        {
            var scripts = Path.Combine(root.FullName, "scripts");
            var external = Path.Combine(scripts, "external");
            Directory.CreateDirectory(external);
            File.WriteAllText(Path.Combine(external, "clip.funscript"), "{\"actions\":[{\"at\":0,\"pos\":10}]}");
            var catalog = new ScriptCatalog(new[] { scripts, external });
            var listed = catalog.List();
            Assert.Single(listed);
            Assert.Equal("clip.funscript", Assert.Single(listed).Id);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void SiblingAxisScriptsAreAssembledOntoThePrimaryFunscript()
    {
        DeviceAxis.InitializeDefaults();
        var root = Directory.CreateTempSubdirectory("mfp-axes-");
        try
        {
            var scripts = Path.Combine(root.FullName, "scripts");
            Directory.CreateDirectory(scripts);
            File.WriteAllText(Path.Combine(scripts, "clip.funscript"),
                "{\"actions\":[{\"at\":0,\"pos\":0},{\"at\":1000,\"pos\":100}]}");
            File.WriteAllText(Path.Combine(scripts, "clip.roll.funscript"),
                "{\"actions\":[{\"at\":0,\"pos\":20},{\"at\":1000,\"pos\":80}]}");
            var evaluator = new RuntimeScriptEvaluator(new ScriptCatalog(scripts),
                NullLogger<RuntimeScriptEvaluator>.Instance);

            Assert.True(evaluator.TryGetTracks("clip.funscript", out var tracks));
            Assert.Contains("L0", tracks.Keys);
            Assert.Contains("R1", tracks.Keys);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
