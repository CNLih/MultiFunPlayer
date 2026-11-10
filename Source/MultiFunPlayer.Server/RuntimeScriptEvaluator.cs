using MultiFunPlayer.Application;
using MultiFunPlayer.Common;
using MultiFunPlayer.Script;

namespace MultiFunPlayer.Server;

public sealed class RuntimeScriptEvaluator
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ScriptEngine> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _failed = new(StringComparer.OrdinalIgnoreCase);
    private const int CacheCapacity = 128;
    private readonly ScriptCatalog _catalog;
    private readonly ILogger<RuntimeScriptEvaluator> _logger;

    public RuntimeScriptEvaluator(ScriptCatalog catalog, ILogger<RuntimeScriptEvaluator> logger)
    {
        _catalog = catalog;
        _logger = logger;
    }

    public event Action? Changed;

    public void RetainScripts(IReadOnlySet<string> scriptIds)
    {
        lock (_gate)
        {
            foreach (var key in _cache.Keys.Where(key => !scriptIds.Contains(key)).ToArray())
                _cache.Remove(key);
            foreach (var key in _failed.Keys.Where(key => !scriptIds.Contains(key)).ToArray())
                _failed.Remove(key);
        }
    }

    public bool TryEvaluate(string scriptId, TimeSpan position,
        IReadOnlyDictionary<string, AxisConfiguration> axisConfigurations, out OutputFrame frame)
    {
        ScriptEngine? evaluator;
        lock (_gate)
        {
            if (!_cache.TryGetValue(scriptId, out evaluator) && !TryLoad(scriptId, out evaluator))
            {
                frame = null!;
                return false;
            }
        }

        frame = evaluator!.Evaluate(position, axisConfigurations);
        return true;
    }

    public void Invalidate(string scriptId)
    {
        lock (_gate)
        {
            _cache.Remove(scriptId);
            _failed.Remove(scriptId);
        }
        Changed?.Invoke();
    }

    private bool TryLoad(string scriptId, out ScriptEngine? evaluator)
    {
        evaluator = null;
        if (_failed.TryGetValue(scriptId, out var retryAfter) && DateTimeOffset.UtcNow < retryAfter)
            return false;
        try
        {
            if (!_catalog.TryRead(scriptId, out var content))
                return LogFailure(scriptId, "The script is no longer in the catalog.");
            var result = FunscriptReader.Default.FromText(content!.Script.Name,
                $"catalog/{content.Script.Id}", content.Content);
            if (!result.IsSuccess)
                return LogFailure(scriptId, "The script could not be parsed as a Funscript.");

            var tracks = new Dictionary<string, AxisScript>(StringComparer.OrdinalIgnoreCase);
            AddTracks(tracks, result, scriptId);
            foreach (var related in RelatedScriptIds(scriptId))
            {
                if (related.Equals(scriptId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!_catalog.TryRead(related, out var sibling) || sibling is null)
                    continue;
                var siblingResult = FunscriptReader.Default.FromText(sibling.Script.Name,
                    $"catalog/{sibling.Script.Id}", sibling.Content);
                if (siblingResult.IsSuccess)
                    AddTracks(tracks, siblingResult, related);
            }
            if (tracks.Count == 0)
                return LogFailure(scriptId, "The script contains no actions.");
            evaluator = new ScriptEngine();
            evaluator.Load(tracks.Values);

            if (_cache.Count >= CacheCapacity)
                _cache.Remove(_cache.Keys.First());
            _cache[scriptId] = evaluator;
            _failed.Remove(scriptId);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return LogFailure(scriptId, exception.Message);
        }
    }


    public bool TryGetTracks(string scriptId, out IReadOnlyDictionary<string, KeyframeCollection> tracks)
    {
        tracks = new Dictionary<string, KeyframeCollection>();
        ScriptEngine? evaluator;
        lock (_gate)
        {
            if (!_cache.TryGetValue(scriptId, out evaluator) && !TryLoad(scriptId, out evaluator))
                return false;
        }
        tracks = evaluator!.Tracks.Where(track => track.Resource.Keyframes is not null)
            .ToDictionary(track => track.AxisName, track => track.Resource.Keyframes!, StringComparer.OrdinalIgnoreCase);
        return tracks.Count > 0;
    }

    private void AddTracks(Dictionary<string, AxisScript> tracks, ScriptReaderResult result, string scriptId)
    {
        DeviceAxis.InitializeDefaults();
        if (result.Resources is { Count: > 0 })
        {
            foreach (var (axis, resource) in result.Resources)
                tracks[axis.Name] = new AxisScript(axis.Name, resource, InterpolationType.Pchip);
            return;
        }
        if (result.Resource is null)
            return;
        var matches = DeviceAxisUtils.FindAxesMatchingName(scriptId).ToArray();
        var axisName = matches.FirstOrDefault()?.Name ?? "L0";
        tracks[axisName] = new AxisScript(axisName, result.Resource, InterpolationType.Pchip);
    }

    private IEnumerable<string> RelatedScriptIds(string scriptId)
    {
        DeviceAxis.InitializeDefaults();
        var normalized = scriptId.Replace('\\', '/');
        var directory = Path.GetDirectoryName(normalized)?.Replace('\\', '/') ?? "";
        var mediaBase = Path.GetFileNameWithoutExtension(DeviceAxisUtils.GetBaseNameWithExtension(Path.GetFileName(normalized)));
        foreach (var script in _catalog.List())
        {
            var other = script.Id.Replace('\\', '/');
            var otherDirectory = Path.GetDirectoryName(other)?.Replace('\\', '/') ?? "";
            if (!string.Equals(directory, otherDirectory, StringComparison.OrdinalIgnoreCase))
                continue;
            var otherBase = Path.GetFileNameWithoutExtension(DeviceAxisUtils.GetBaseNameWithExtension(script.Name));
            if (string.Equals(otherBase, mediaBase, StringComparison.OrdinalIgnoreCase))
                yield return script.Id;
        }
    }

    private bool LogFailure(string scriptId, string reason)
    {
        if (!_failed.ContainsKey(scriptId))
            _logger.LogWarning("Runtime script {ScriptId} is unavailable: {Reason}", scriptId, reason);
        if (_failed.Count >= CacheCapacity)
            _failed.Remove(_failed.Keys.First());
        _failed[scriptId] = DateTimeOffset.UtcNow.AddSeconds(5);
        return false;
    }
}
