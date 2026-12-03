using System.IO.Compression;
using Microsoft.Extensions.Logging.Abstractions;

namespace MultiFunPlayer.Server.Tests;

[Collection("Server environment")]
public sealed class ScriptLibraryTests
{
    [Fact]
    public void Scoped_id_does_not_depend_on_root_order_and_groups_its_actual_sidecar()
    {
        var root = Directory.CreateTempSubdirectory("mfp-scoped-script-");
        try
        {
            var first = root.CreateSubdirectory("one").FullName;
            var second = root.CreateSubdirectory("two").FullName;
            const string left = """{"actions":[{"at":0,"pos":20},{"at":1000,"pos":20}]}""";
            const string right = """{"actions":[{"at":0,"pos":80},{"at":1000,"pos":80}]}""";
            File.WriteAllText(Path.Combine(first, "movie.funscript"), left);
            File.WriteAllText(Path.Combine(second, "movie.funscript"), right);
            File.WriteAllText(Path.Combine(second, "movie.roll.funscript"), right);
            var catalog = new ScriptCatalog([first, second]);
            var duplicate = Assert.Single(catalog.List(), x => x.Id.StartsWith("@root/", StringComparison.Ordinal));
            Assert.True(catalog.TryRead("movie.funscript", out var bare));
            Assert.Equal(left, bare!.Content);
            Assert.True(catalog.TryRead(duplicate.Id, out var namespaced));
            Assert.Equal(right, namespaced!.Content);
            Assert.True(new ScriptCatalog([second, first]).TryRead(duplicate.Id, out var reordered));
            Assert.Equal(right, reordered!.Content);
            var runtime = new RuntimeScriptEvaluator(catalog, NullLogger<RuntimeScriptEvaluator>.Instance);
            Assert.True(runtime.TryGetTracks(duplicate.Id, out var tracks));
            Assert.Equal(["L0", "R1"], tracks.Keys.Order().ToArray());
            Assert.True(runtime.TryGetTracks("movie.funscript", out var onlyPrimary));
            Assert.Equal("L0", Assert.Single(onlyPrimary).Key);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Archive_entries_are_listed_and_read_without_extraction_or_writes()
    {
        var root = Directory.CreateTempSubdirectory("mfp-archive-script-");
        try
        {
            var zip = Path.Combine(root.FullName, "session.zip");
            const string content = """{"actions":[{"at":0,"pos":70},{"at":1000,"pos":70}]}""";
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(archive.CreateEntry("clips/session.funscript").Open()))
                    writer.Write(content);
                using var ignored = new StreamWriter(archive.CreateEntry("notes.txt").Open());
                ignored.Write("not a script");
            }
            var catalog = new ScriptCatalog(root.FullName);
            var entry = Assert.Single(catalog.List());
            Assert.StartsWith("@zip/", entry.Id);
            Assert.True(catalog.Contains(entry.Id));
            Assert.True(catalog.TryRead(entry.Id, out var read, out var failure));
            Assert.Equal(ScriptReadFailure.None, failure);
            Assert.Equal(content, read!.Content);
            Assert.False(catalog.TryWrite(entry.Id, content, true, out _, out _, out _));
            Assert.Equal(zip, Assert.Single(Directory.GetFiles(root.FullName)));
        }
        finally { root.Delete(recursive: true); }
    }
}
