using System.IO;
using System.Text.Json;

namespace SvuSessionsLauncher.Services;

/// <summary>
/// Remembers the last availability answer for an archive session so a repeat
/// pass does not select every row again. The archive has no bulk endpoint: a
/// file link appears only after a row postback, and the owner's 32-session
/// tutor costs roughly 12-18 seconds per sweep. The cache is keyed by the
/// session's grid identity, never by row index, so a newly scheduled session
/// is still checked and a shifted row cannot inherit another session's links.
///
/// A positive answer is kept for <see cref="PositiveTtl"/>; a negative answer
/// expires after <see cref="NegativeTtl"/> because a recording can appear after
/// the class ends. A cached link that the archive has since purged fails the
/// download immediately through the existing 404 path; it is never treated as
/// a successful download.
/// </summary>
public sealed class AvailabilityCache
{
    private static readonly TimeSpan PositiveTtl = TimeSpan.FromHours(12);
    private static readonly TimeSpan NegativeTtl = TimeSpan.FromMinutes(15);
    private const int MaxEntries = 4000;
    private const int SchemaVersion = 1;

    private readonly object _gate = new();
    private readonly Dictionary<string, AvailabilityEntry> _entries = new(StringComparer.Ordinal);
    private readonly string _path;
    private readonly Func<DateTimeOffset> _now;
    private bool _loaded;
    private bool _dirty;

    public AvailabilityCache()
        : this(AppPaths.AvailabilityFile)
    {
    }

    /// <summary>An explicit file keeps a harness off the owner's live cache.</summary>
    public AvailabilityCache(string path)
        : this(path, static () => DateTimeOffset.UtcNow)
    {
    }

    internal AvailabilityCache(string path, Func<DateTimeOffset> now)
    {
        _path = path;
        _now = now;
    }

    /// <summary>
    /// Returns the cached answer for a session. <paramref name="links"/> is
    /// empty when the session had no recording at the last check; the caller
    /// must distinguish that from a miss by the return value.
    /// </summary>
    public bool TryGet(SvuSession session, out IReadOnlyList<string> links)
    {
        links = Array.Empty<string>();
        string key = session.CacheKey;
        lock (_gate)
        {
            EnsureLoaded();
            if (!_entries.TryGetValue(key, out var entry))
            {
                return false;
            }

            TimeSpan ttl = entry.Links.Count > 0 ? PositiveTtl : NegativeTtl;
            if (_now() - entry.CheckedAt > ttl)
            {
                _entries.Remove(key);
                _dirty = true;
                return false;
            }

            links = entry.Links.ToArray();
            return true;
        }
    }

    /// <summary>Records the answer from a completed row selection.</summary>
    public void Set(SvuSession session, IReadOnlyList<string> links)
    {
        string key = session.CacheKey;
        lock (_gate)
        {
            EnsureLoaded();
            _entries[key] = new AvailabilityEntry
            {
                Links = links.ToList(),
                CheckedAt = _now()
            };
            _dirty = true;

            if (_entries.Count > MaxEntries)
            {
                // A term's session list is a few hundred rows at most; this
                // bound only matters after many terms have been visited. Drop
                // the oldest answers first so the current term stays warm.
                foreach (string oldest in _entries
                    .OrderBy(pair => pair.Value.CheckedAt)
                    .Take(_entries.Count - MaxEntries)
                    .Select(pair => pair.Key)
                    .ToList())
                {
                    _entries.Remove(oldest);
                }
            }
        }
    }

    /// <summary>
    /// Writes the cache once per completed pass. A failed or cancelled pass is
    /// not persisted: its partial answers would make the next pass look
    /// complete while some classes were never checked.
    /// </summary>
    public void Save()
    {
        lock (_gate)
        {
            if (!_dirty)
            {
                return;
            }

            try
            {
                var document = new AvailabilityDocument
                {
                    Entries = new Dictionary<string, AvailabilityEntry>(_entries, StringComparer.Ordinal)
                };
                AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(document));
                _dirty = false;
            }
            catch
            {
                // A cache write must never fail a downloads pass.
            }
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        try
        {
            if (!File.Exists(_path))
            {
                return;
            }

            var document = JsonSerializer.Deserialize<AvailabilityDocument>(File.ReadAllText(_path));
            if (document is not { Version: SchemaVersion } || document.Entries is null)
            {
                return;
            }

            foreach (var pair in document.Entries)
            {
                if (pair.Value?.Links is { } entryLinks)
                {
                    _entries[pair.Key] = new AvailabilityEntry
                    {
                        Links = entryLinks.Where(link => !string.IsNullOrEmpty(link)).ToList(),
                        CheckedAt = pair.Value.CheckedAt
                    };
                }
            }
        }
        catch
        {
            // A corrupt cache is a cold cache, not an error.
        }
    }
}

/// <summary>One session's last availability answer. Public members are the JSON shape.</summary>
internal sealed class AvailabilityEntry
{
    public List<string> Links { get; set; } = new();
    public DateTimeOffset CheckedAt { get; set; }
}

/// <summary>The on-disk shape of <see cref="AvailabilityCache"/>.</summary>
internal sealed class AvailabilityDocument
{
    public int Version { get; set; } = 1;
    public Dictionary<string, AvailabilityEntry> Entries { get; set; } = new(StringComparer.Ordinal);
}
