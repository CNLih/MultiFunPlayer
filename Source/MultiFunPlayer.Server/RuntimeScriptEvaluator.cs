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
            var group = ScriptGroupKey(scriptId);
            foreach (var cached in _cache.Keys.Where(key => SameGroup(key, group)).ToArray())
                _cache.Remove(cached);
            foreach (var failed in _failed.Keys.Where(key => SameGroup(key, group)).ToArray())
                _failed.Remove(failed);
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
            if (result.IsMultiAxis)
            {
                // An explicit multi-axis document owns the group, including
                // intentionally absent tracks (desktop local lookup semantics).
                AddTracks(tracks, result, scriptId);
            }
            else
            {
                var siblings = new List<(string Id, string Name, ScriptReaderResult Result)>();
                foreach (var related in RelatedScriptIds(scriptId))
                {
                    if (related.Equals(scriptId, StringComparison.OrdinalIgnoreCase)
                        || !_catalog.TryRead(related, out var sibling) || sibling is null)
                        continue;
                    var parsed = FunscriptReader.Default.FromText(sibling.Script.Name,
                        $"catalog/{sibling.Script.Id}", sibling.Content);
                    if (parsed.IsSuccess)
                        siblings.Add((related, sibling.Script.Name, parsed));
                }

                var groupMulti = siblings.FirstOrDefault(item => item.Result.IsMultiAxis);
                if (groupMulti.Result is not null)
                    AddTracks(tracks, groupMulti.Result, groupMulti.Id);
                else
                {
                    AddTracks(tracks, result, scriptId);
                    var mediaName = ScriptGroupKey(scriptId).Name + ".funscript";
                    foreach (var axis in DeviceAxis.All)
                    {
                        if (tracks.ContainsKey(axis.Name))
                            continue;
                        foreach (var sibling in DeviceAxisUtils.FindNamesMatchingAxis(axis, siblings, x => x.Name, mediaName))
                        {
                            if (sibling.Result.Resource is not { } resource)
                                continue;
                            tracks.Add(axis.Name, new AxisScript(axis.Name, resource, InterpolationType.Pchip));
                            break;
                        }
                    }
                }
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


    public bool TryGetResources(string scriptId, out IReadOnlyCollection<AxisScript> resources)
    {
        lock (_gate)
        {
            if (!_cache.TryGetValue(scriptId, out var evaluator) && !TryLoad(scriptId, out evaluator))
            {
                resources = [];
                return false;
            }
            resources = evaluator!.Tracks;
            return resources.Count > 0;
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
        var group = ScriptGroupKey(scriptId);
        return _catalog.List().Select(script => script.Id).Where(id => SameGroup(id, group))
            .Order(StringComparer.OrdinalIgnoreCase).ThenBy(id => id, StringComparer.Ordinal);
    }

    private bool SameGroup(string scriptId, (string Directory, string Name) group)
    {
        var candidate = ScriptGroupKey(scriptId);
        return string.Equals(candidate.Directory, group.Directory,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            && string.Equals(candidate.Name, group.Name, StringComparison.OrdinalIgnoreCase);
    }

    private (string Directory, string Name) ScriptGroupKey(string scriptId)
    {
        DeviceAxis.InitializeDefaults();
        var normalized = _catalog.ActualLocationKey(scriptId);
        var separator = normalized.LastIndexOf('/');
        var directory = normalized[..(separator + 1)];
        var baseName = DeviceAxisUtils.GetBaseNameWithExtension(normalized[(separator + 1)..]);
        return (directory, Path.GetFileNameWithoutExtension(baseName));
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
