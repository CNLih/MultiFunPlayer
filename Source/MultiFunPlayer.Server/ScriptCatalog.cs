using System.Collections.Immutable;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MultiFunPlayer.Server;

public enum ScriptReadFailure { None, NotFound, Forbidden, Unreadable }

/// <summary>
/// A library of scripts rooted at one or more directories (for example the
/// fnOS scripts share plus any granted shared folders). Script ids are the
/// paths relative to their root (forward slashes), so files inside
/// subdirectories are addressable and searchable. Every read/write re-resolves
/// and re-checks the path against its root to stay traversal-safe.
/// </summary>
public sealed class ScriptCatalog
{
    private static readonly ImmutableHashSet<string> Extensions =
        ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, ".funscript", ".json");
    private const long MaximumScriptBytes = 8 * 1024 * 1024;
    private const long MaximumArchiveBytes = 256 * 1024 * 1024;
    private const int MaximumArchiveEntries = 4096;
    private const string RootPrefix = "@root/";
    private const string ArchivePrefix = "@zip/";
    private static readonly StringComparer PhysicalPathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly EnumerationOptions LibraryEnumeration = new()
    {
        RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
    };
    private readonly ImmutableArray<string> _roots;

    /// <summary>The absolute resolved script roots in configuration order.</summary>
    public IReadOnlyList<string> Roots => _roots;

    public ScriptCatalog(IConfiguration configuration, IHostEnvironment environment)
    {
        var configured = configuration["MultiFunPlayer:ScriptsPath"]
            ?? Environment.GetEnvironmentVariable("MFP_SCRIPTS_ROOT")
            ?? Environment.GetEnvironmentVariable("MFP_SCRIPTS_PATH")
            ?? "scripts";
        var configuredList = configuration["MultiFunPlayer:ScriptsPaths"]
            ?? Environment.GetEnvironmentVariable("MFP_SCRIPTS_PATHS");
        var roots = SplitPathList(configuredList);
        if (roots.Length == 0)
            roots = [configured];
        _roots = roots
            .Select(path => Path.GetFullPath(Path.IsPathRooted(path)
                ? path
                : Path.Combine(environment.ContentRootPath, path)))
            .Select(Path.TrimEndingDirectorySeparator)
            .Distinct(PhysicalPathComparer)
            .ToImmutableArray();
        foreach (var root in _roots)
        {
            Directory.CreateDirectory(root);
            EnsureNotReparse(root);
        }
    }

    public ScriptCatalog(IReadOnlyList<string> roots)
    {
        if (roots is null || roots.Count == 0)
            throw new ArgumentException("At least one scripts root is required.", nameof(roots));
        _roots = roots.Select(path => Path.GetFullPath(path))
            .Select(Path.TrimEndingDirectorySeparator)
            .Distinct(PhysicalPathComparer)
            .ToImmutableArray();
        foreach (var root in _roots)
        {
            Directory.CreateDirectory(root);
            EnsureNotReparse(root);
        }
    }

    public ScriptCatalog(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            throw new ArgumentException("A scripts root is required.", nameof(root));
        _roots = [Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))];
        Directory.CreateDirectory(_roots[0]);
        EnsureNotReparse(_roots[0]);
    }

    /// <summary>Split a ";" (or ":") separated list of paths, ignoring empties.</summary>
    private static string[] SplitPathList(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return [];
        return value
            .Split([';', ':'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(part => !string.IsNullOrWhiteSpace(part))
            .ToArray();
    }

    /// <summary>All scripts across every root and subdirectory, ordered by id.</summary>
    public IReadOnlyList<ScriptDescriptor> List()
    {
        var physical = new Dictionary<string, (string Root, string Relative)>(PhysicalPathComparer);
        foreach (var root in _roots)
        {
            if (!Directory.Exists(root))
                continue;
            foreach (var path in Directory.EnumerateFiles(root, "*", LibraryEnumeration))
            {
                if (!Extensions.Contains(Path.GetExtension(path)) && !IsArchive(path))
                    continue;
                var fullPath = Path.GetFullPath(path);
                var relative = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
                if (!physical.TryGetValue(fullPath, out var existing) || relative.Length < existing.Relative.Length)
                    physical[fullPath] = (root, relative);
            }
        }

        var result = new List<ScriptDescriptor>();
        foreach (var (path, location) in physical)
        {
            var isArchive = IsArchive(path);
            // Archive member IDs are new and always include stable source-root
            // identity; reordering roots must not retarget an existing member.
            var id = !isArchive && !IsVirtualId(location.Relative) && TryResolveFile(location.Relative, out var unscoped, out _)
                && PhysicalPathComparer.Equals(path, unscoped)
                ? location.Relative : $"{RootPrefix}{RootToken(location.Root)}/{location.Relative}";
            var file = new FileInfo(path);
            if (!isArchive)
            {
                result.Add(new ScriptDescriptor(id, file.Name, file.Length, file.LastWriteTimeUtc));
                continue;
            }
            try
            {
                using var archive = OpenArchive(path);
                var entries = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in archive.Entries)
                {
                    if (!IsScriptEntry(entry) || !entries.Add(entry.FullName))
                        continue;
                    result.Add(new ScriptDescriptor(ArchiveId(id, entry.FullName), entry.Name, entry.Length, file.LastWriteTimeUtc));
                }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                // A broken library archive must not hide unrelated scripts.
            }
        }
        return result.OrderBy(descriptor => descriptor.Id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(descriptor => descriptor.Id, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Scripts whose id or file name contains <paramref name="query"/> (ordinal-ignore-case).</summary>
    public IReadOnlyList<ScriptDescriptor> Search(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return List();
        return List()
            .Where(descriptor => descriptor.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                || descriptor.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    /// <summary>Relative directory paths across every root (used by the script folder browser).</summary>
    public IReadOnlyList<string> ListFolders()
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in _roots)
        {
            if (!Directory.Exists(root))
                continue;
            var rootPath = Path.GetFullPath(root);
            foreach (var directory in Directory.EnumerateDirectories(root, "*", LibraryEnumeration))
            {
                if (IsReparsePoint(directory))
                    continue;
                folders.Add(Path.GetRelativePath(rootPath, directory).Replace('\\', '/'));
            }
        }
        return folders.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public bool Contains(string id)
    {
        if (id.StartsWith(ArchivePrefix, StringComparison.Ordinal))
            return TryRead(id, out _);
        return Extensions.Contains(Path.GetExtension(id)) && TryResolveFile(id, out _, out _);
    }

    public bool TryRead(string id, out ScriptContentResponse? response)
        => TryRead(id, out response, out _);

    public bool TryRead(string id, out ScriptContentResponse? response, out ScriptReadFailure failure)
    {
        response = null;
        failure = ScriptReadFailure.NotFound;
        try
        {
            if (id.StartsWith(ArchivePrefix, StringComparison.Ordinal))
            {
                if (!TryParseArchiveId(id, out var archiveId, out var entryName)
                    || !TryResolveFile(archiveId, out var path, out _) || !IsArchive(path))
                    return false;
                using var archive = OpenArchive(path);
                if (archive.GetEntry(entryName) is not { } entry || !IsScriptEntry(entry))
                    return false;
                using var content = entry.Open();
                response = new(new ScriptDescriptor(id, entry.Name, entry.Length, File.GetLastWriteTimeUtc(path)), ReadLimited(content));
            }
            else
            {
                if (!Extensions.Contains(Path.GetExtension(id)) || !TryResolveFile(id, out var path, out var root))
                    return false;
                var file = new FileInfo(path);
                var relative = id.StartsWith(RootPrefix, StringComparison.Ordinal) ? id
                    : Path.GetRelativePath(root, path).Replace('\\', '/');
                using var content = file.OpenRead();
                response = new(new ScriptDescriptor(relative, file.Name, file.Length, file.LastWriteTimeUtc), ReadLimited(content));
            }
            failure = ScriptReadFailure.None;
            return true;
        }
        catch (UnauthorizedAccessException) { failure = ScriptReadFailure.Forbidden; }
        catch (Exception error) when (error is IOException or InvalidDataException) { failure = ScriptReadFailure.Unreadable; }
        return false;
    }

    // Group routes by the resolved real directory (or directory in a specific
    // archive), not by the shape of a public alias or a root-qualified ID.
    internal string ActualLocationKey(string id)
    {
        if (id.StartsWith(ArchivePrefix, StringComparison.Ordinal)
            && TryParseArchiveId(id, out var archiveId, out var entryName)
            && TryResolveFile(archiveId, out var archivePath, out _))
            return archivePath.Replace('\\', '/') + "\0/" + entryName;
        return TryResolveFile(id, out var path, out _) ? path.Replace('\\', '/') : id.Replace('\\', '/');
    }

    private static bool IsArchive(string path)
        => string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase);

    private static bool IsScriptEntry(ZipArchiveEntry entry)
        => entry.Length <= MaximumScriptBytes && string.Equals(Path.GetExtension(entry.Name), ".funscript", StringComparison.OrdinalIgnoreCase)
            && TryNormalizeRelative(entry.FullName, out var normalized) && normalized == entry.FullName;

    private static ZipArchive OpenArchive(string path)
    {
        if (new FileInfo(path).Length > MaximumArchiveBytes)
            throw new InvalidDataException("Archive exceeds the catalog size limit.");
        var archive = ZipFile.OpenRead(path);
        try
        {
            if (archive.Entries.Count > MaximumArchiveEntries)
                throw new InvalidDataException("Archive has too many entries.");
            return archive;
        }
        catch { archive.Dispose(); throw; }
    }

    private static string ReadLimited(Stream source)
    {
        using var data = new MemoryStream();
        var buffer = new byte[65536];
        while (true)
        {
            var size = source.Read(buffer);
            if (size == 0)
                break;
            if (data.Length + size > MaximumScriptBytes)
                throw new InvalidDataException("Script exceeds the catalog read limit.");
            data.Write(buffer, 0, size);
        }
        data.Position = 0;
        using var reader = new StreamReader(data, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string ArchiveId(string id, string entry)
        => $"{ArchivePrefix}{Convert.ToHexStringLower(Encoding.UTF8.GetBytes(id))}/{entry}";

    private static bool TryParseArchiveId(string id, out string archive, out string entry)
    {
        archive = entry = string.Empty;
        var separator = id.IndexOf('/', ArchivePrefix.Length);
        if (separator <= ArchivePrefix.Length || separator - ArchivePrefix.Length > 8192
            || !TryNormalizeRelative(id[(separator + 1)..], out entry) || entry != id[(separator + 1)..])
            return false;
        try
        {
            archive = Encoding.UTF8.GetString(Convert.FromHexString(id[ArchivePrefix.Length..separator]));
            return ArchiveId(archive, entry) == id;
        }
        catch (FormatException) { return false; }
    }

    /// <summary>Create a (possibly nested) folder under the primary writable root.</summary>
    public bool TryCreateFolder(string? relativePath, out string? folder, out string? error)
    {
        folder = null;
        error = null;
        if (!TryNormalizeRelative(relativePath, out var normalized))
        {
            error = "Folder path is invalid.";
            return false;
        }
        if (normalized.Length == 0)
        {
            error = "A folder path is required.";
            return false;
        }
        var root = _roots[0];
        var target = Path.GetFullPath(Path.Combine(root, normalized));
        if (!IsUnderRoot(root, target) || IsReparsePoint(target))
        {
            error = "The folder path is outside the configured root.";
            return false;
        }
        try
        {
            Directory.CreateDirectory(target);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error = $"Could not create folder: {exception.Message}";
            return false;
        }
        folder = normalized;
        return true;
    }

    /// <summary>Remove a folder (recursively) from any writable root.</summary>
    public bool TryDeleteFolder(string? relativePath, out string? error)
    {
        error = null;
        if (!TryNormalizeRelative(relativePath, out var normalized) || normalized.Length == 0)
        {
            error = "Folder path is invalid.";
            return false;
        }
        foreach (var root in _roots)
        {
            var target = Path.GetFullPath(Path.Combine(root, normalized));
            if (!IsUnderRoot(root, target) || IsReparsePoint(target))
                continue;
            if (!Directory.Exists(target))
            {
                error = "Folder not found.";
                return false;
            }
            try
            {
                Directory.Delete(target, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                error = $"Could not delete folder: {exception.Message}";
                return false;
            }
            return true;
        }
        error = "Folder path is outside the configured roots.";
        return false;
    }

    private bool TryResolveFile(string id, out string fullPath, out string resolvedRoot)
    {
        resolvedRoot = fullPath = string.Empty;
        if (!TryResolveIdPath(id, out var normalized, out var scope))
            return false;
        foreach (var root in scope is null ? _roots : [scope])
        {
            var candidate = Path.GetFullPath(Path.Combine(root, normalized));
            if (IsUnderRoot(root, candidate) && File.Exists(candidate) && !PathHasReparsePoint(root, candidate))
            {
                fullPath = candidate;
                resolvedRoot = root;
                return true;
            }
        }
        return false;
    }

    private bool TryResolveIdPath(string id, out string relative, out string? scope)
    {
        scope = null;
        if (!TryNormalizeRelative(id, out relative) || relative.Length == 0 || relative.StartsWith(ArchivePrefix, StringComparison.Ordinal))
            return false;
        if (!relative.StartsWith(RootPrefix, StringComparison.Ordinal))
            return true;
        var separator = relative.IndexOf('/', RootPrefix.Length);
        if (separator != RootPrefix.Length + 64 || separator == relative.Length - 1)
            return false;
        var token = relative[RootPrefix.Length..separator];
        scope = _roots.FirstOrDefault(root => RootToken(root) == token);
        relative = relative[(separator + 1)..];
        return scope is not null;
    }

    private static bool IsVirtualId(string id) => id.StartsWith(RootPrefix, StringComparison.Ordinal)
        || id.StartsWith(ArchivePrefix, StringComparison.Ordinal);

    private static string RootToken(string root)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(root)));

    public bool TryWrite(string? id, string? content, bool overwrite,
        out ScriptDescriptor? descriptor, out string? error, out bool conflict)
    {
        descriptor = null;
        error = null;
        conflict = false;
        if (id is null || !TryResolveIdPath(id, out var normalized, out var scope)
            || !Extensions.Contains(Path.GetExtension(normalized)))
        {
            error = "id must be a relative path ending in .funscript or .json.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            error = "content is required.";
            return false;
        }

        if (Encoding.UTF8.GetByteCount(content) > MaximumScriptBytes)
        {
            error = "content exceeds the 8 MiB upload limit.";
            return false;
        }

        var root = TryResolveFile(id, out _, out var currentRoot) ? currentRoot : scope ?? FindRootForParent(normalized);
        if (root is null)
        {
            error = "The script path is outside the configured roots.";
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            var fullPath = Path.GetFullPath(Path.Combine(root, normalized));
            if (!IsUnderRoot(root, fullPath) || PathHasReparsePoint(root, fullPath))
            {
                error = "The script path is outside the configured root or uses a symbolic link.";
                return false;
            }

            if (File.Exists(fullPath) && !overwrite)
            {
                conflict = true;
                return false;
            }

            var directory = Path.GetDirectoryName(fullPath)!;
            Directory.CreateDirectory(directory);
            var temporary = Path.Combine(directory, $".{Path.GetFileName(normalized)}.{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(temporary, content, Encoding.UTF8);
                File.Move(temporary, fullPath, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(temporary))
                        File.Delete(temporary);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            var file = new FileInfo(fullPath);
            descriptor = new ScriptDescriptor(scope is null ? normalized : $"{RootPrefix}{RootToken(root)}/{normalized}",
                file.Name, file.Length, file.LastWriteTimeUtc);
            return true;
        }
        catch (JsonException)
        {
            error = "content must be valid JSON.";
            return false;
        }
    }

    private static bool TryNormalizeRelative(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
            return false;
        var candidate = value.Replace('\\', '/').Trim();
        if (candidate.StartsWith('/') || candidate.Contains(".."))
            return false;
        if (candidate.Contains('\0'))
            return false;
        normalized = candidate.Trim('/');
        return true;
    }

    private string? FindRootForParent(string relativePath)
    {
        // Prefer a root that already contains the parent directory; otherwise the primary root.
        var parent = relativePath.Contains('/') ? relativePath[..relativePath.LastIndexOf('/')] : string.Empty;
        foreach (var root in _roots)
        {
            if (parent.Length == 0)
                return root;
            var candidate = Path.GetFullPath(Path.Combine(root, parent));
            if (Directory.Exists(candidate) && IsUnderRoot(root, candidate))
                return root;
        }
        return _roots.FirstOrDefault();
    }

    private static bool IsUnderRoot(string root, string path)
    {
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool PathHasReparsePoint(string root, string path)
    {
        for (string? current = path; current is not null && IsUnderRoot(root, current); current = Path.GetDirectoryName(current))
            if (IsReparsePoint(current))
                return true;
        return IsReparsePoint(root);
    }

    private static void EnsureNotReparse(string path)
    {
        if (IsReparsePoint(path))
            throw new UnauthorizedAccessException("The scripts root cannot be a symbolic link or reparse point.");
    }

    private static bool IsReparsePoint(string path)
        => (File.Exists(path) || Directory.Exists(path))
            && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
}
