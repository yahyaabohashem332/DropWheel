using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;
using Petal.Engines.Imaging;

namespace Petal.Recipes.Search;

public enum IndexedKind
{
    Picture,
    Video,
    Document,
    Audio,
    Other,
}

/// <param name="ByMeaning">Found by what the picture or video shows, rather than by words in it or its name.</param>
/// <param name="Snippet">For word matches: the words around the match, with the match between « and ».</param>
public sealed record SearchHit(string Path, IndexedKind Kind, double Score, bool ByMeaning, string? Snippet = null);

public sealed record SearchResults(IReadOnlyList<SearchHit> ByMeaning, IReadOnlyList<SearchHit> ByWords);

/// <summary>How reading a file went.</summary>
public enum ReadOutcome
{
    Read,
    /// <summary>It can't be read; not tried again until it changes.</summary>
    Failed,
    /// <summary>Another program has it open: tried again after the next scan.</summary>
    Held,
    /// <summary>It took too long: tried again after the next scan, a few times.</summary>
    TooSlow,
    /// <summary>Its drive is gone, or its content is only in the cloud: read once a scan finds it here.</summary>
    NotHere,
}

/// <summary>Counts for the status line.</summary>
public readonly record struct IndexStatus(int Files, int Waiting, int Pictures);

/// <summary>
/// The search index, kept on this PC (%LOCALAPPDATA%\Petal\search.db): every file's name and the
/// text inside it in a full-text table, and for pictures and videos what they show, as a CLIP
/// vector. Nothing in it ever leaves the PC.
/// </summary>
public sealed class SearchIndex : IDisposable
{
    // What the numbers of the state column mean (0: waiting to be read).
    private const int Done = 1, Failed = 2, NotHere = 3, Later = 4;

    /// <summary>How many times a file that takes too long is read.</summary>
    private const int MostTries = 3;
    private readonly SqliteConnection _db;
    private readonly Lock _gate = new();
    private List<(long Id, float[] Vector)>? _vectors;

    public static string DefaultPath { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Petal", "search.db");

    public SearchIndex(string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        Execute("""
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            CREATE TABLE IF NOT EXISTS files (
                id INTEGER PRIMARY KEY,
                path TEXT NOT NULL UNIQUE COLLATE NOCASE,
                size INTEGER NOT NULL,
                modified INTEGER NOT NULL,
                kind INTEGER NOT NULL,
                state INTEGER NOT NULL,
                seen INTEGER NOT NULL DEFAULT 0,
                vector BLOB);
            CREATE INDEX IF NOT EXISTS files_state ON files(state);
            CREATE VIRTUAL TABLE IF NOT EXISTS words USING fts5(name, body, tokenize = 'unicode61 remove_diacritics 2');
            """);
        // Added later: an index made before is kept.
        using var columns = _db.CreateCommand();
        columns.CommandText = "SELECT COUNT(*) FROM pragma_table_info('files') WHERE name = 'tries'";
        if (Convert.ToInt64(columns.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 0)
            Execute("ALTER TABLE files ADD COLUMN tries INTEGER NOT NULL DEFAULT 0");
    }

    private void Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = _db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    public IndexStatus Status()
    {
        lock (_gate)
        {
            using var command = _db.CreateCommand();
            command.CommandText = "SELECT COUNT(*), SUM(state = 0), SUM(vector IS NOT NULL) FROM files";
            using var reader = command.ExecuteReader();
            reader.Read();
            return new IndexStatus(reader.GetInt32(0), reader.IsDBNull(1) ? 0 : reader.GetInt32(1), reader.IsDBNull(2) ? 0 : reader.GetInt32(2));
        }
    }

    /// <summary>
    /// Records the files found in a scan. New and changed files wait to be read; files from
    /// <paramref name="roots"/> that weren't found any more are forgotten.
    /// </summary>
    public void Update(IReadOnlyCollection<FileInfo> files, IReadOnlyCollection<string> roots)
    {
        lock (_gate)
        {
            long scan = DateTime.UtcNow.Ticks;
            using var transaction = _db.BeginTransaction();
            using var upsert = _db.CreateCommand();
            upsert.Transaction = transaction;
            upsert.CommandText = """
                INSERT INTO files (path, size, modified, kind, state, seen) VALUES ($path, $size, $modified, $kind, 0, $scan)
                ON CONFLICT(path) DO UPDATE SET
                    state = CASE WHEN files.size = excluded.size AND files.modified = excluded.modified
                            AND NOT (files.state = 3 AND $here) AND NOT (files.state = 4 AND files.tries < $tries) THEN files.state ELSE 0 END,
                    tries = CASE WHEN files.size = excluded.size AND files.modified = excluded.modified THEN files.tries ELSE 0 END,
                    vector = CASE WHEN files.size = excluded.size AND files.modified = excluded.modified THEN files.vector ELSE NULL END,
                    size = excluded.size, modified = excluded.modified, kind = excluded.kind, seen = excluded.seen
                """;
            var path = upsert.Parameters.Add("$path", SqliteType.Text);
            var size = upsert.Parameters.Add("$size", SqliteType.Integer);
            var modified = upsert.Parameters.Add("$modified", SqliteType.Integer);
            var kind = upsert.Parameters.Add("$kind", SqliteType.Integer);
            var here = upsert.Parameters.Add("$here", SqliteType.Integer);
            upsert.Parameters.AddWithValue("$scan", scan);
            upsert.Parameters.AddWithValue("$tries", MostTries);
            foreach (var file in files)
            {
                here.Value = Petal.Core.Util.OnThisPc.IsElsewhere(file.Attributes) ? 0 : 1;
                path.Value = file.FullName;
                size.Value = file.Length;
                modified.Value = file.LastWriteTimeUtc.Ticks;
                kind.Value = (int)KindOf(file.FullName);
                upsert.ExecuteNonQuery();
            }
            // Gone from the folders that were scanned: forget them (and their words).
            foreach (var root in roots)
            {
                using var forget = _db.CreateCommand();
                forget.Transaction = transaction;
                forget.CommandText = """
                    DELETE FROM words WHERE rowid IN (SELECT id FROM files WHERE seen <> $scan AND (path LIKE $prefix ESCAPE '\'));
                    DELETE FROM files WHERE seen <> $scan AND (path LIKE $prefix ESCAPE '\');
                    """;
                forget.Parameters.AddWithValue("$scan", scan);
                forget.Parameters.AddWithValue("$prefix", Under(root));
                forget.ExecuteNonQuery();
            }
            transaction.Commit();
            _vectors = null;
        }
    }

    /// <summary>
    /// Forgets every file that isn't in one of these folders: one taken out of the search isn't searched any more, and
    /// nothing of it is kept.
    /// </summary>
    public void Keep(IReadOnlyList<string> roots)
    {
        if (roots.Count == 0)
            return;
        lock (_gate)
        {
            using var transaction = _db.BeginTransaction();
            using var forget = _db.CreateCommand();
            forget.Transaction = transaction;
            var kept = string.Join(" OR ", roots.Select((_, i) => $@"path LIKE $root{i} ESCAPE '\'"));
            forget.CommandText = $"""
                DELETE FROM words WHERE rowid IN (SELECT id FROM files WHERE NOT ({kept}));
                DELETE FROM files WHERE NOT ({kept});
                """;
            for (int i = 0; i < roots.Count; i++)
                forget.Parameters.AddWithValue($"$root{i}", Under(roots[i]));
            if (forget.ExecuteNonQuery() > 0)
                _vectors = null;
            transaction.Commit();
        }
    }

    /// <summary>What the paths inside a folder are like. A drive's own path ("D:\") already ends as it should.</summary>
    private static string Under(string root)
    {
        var folder = Path.GetFullPath(root);
        return Like(folder.EndsWith(Path.DirectorySeparatorChar) ? folder : folder + Path.DirectorySeparatorChar) + "%";
    }

    private static string Like(string text) => text.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");

    public static IndexedKind KindOf(string path) => Petal.Core.Formats.Formats.FromPath(path)?.Family switch
    {
        Petal.Core.Formats.FormatFamily.Image or Petal.Core.Formats.FormatFamily.Vector => IndexedKind.Picture,
        Petal.Core.Formats.FormatFamily.Video => IndexedKind.Video,
        Petal.Core.Formats.FormatFamily.Audio => IndexedKind.Audio,
        Petal.Core.Formats.FormatFamily.Pdf or Petal.Core.Formats.FormatFamily.Document or Petal.Core.Formats.FormatFamily.Text
            or Petal.Core.Formats.FormatFamily.Ebook or Petal.Core.Formats.FormatFamily.Slides or Petal.Core.Formats.FormatFamily.Spreadsheet
            or Petal.Core.Formats.FormatFamily.Subtitle => IndexedKind.Document,
        _ => IndexedKind.Other,
    };

    /// <summary>Files waiting to be read: pictures first (quick, and what meaning search is for).</summary>
    public IReadOnlyList<(long Id, string Path, IndexedKind Kind)> Waiting(int count)
    {
        lock (_gate)
        {
            using var command = _db.CreateCommand();
            command.CommandText = "SELECT id, path, kind FROM files WHERE state = 0 ORDER BY kind = 0 DESC, modified DESC LIMIT $count";
            command.Parameters.AddWithValue("$count", count);
            using var reader = command.ExecuteReader();
            var list = new List<(long, string, IndexedKind)>();
            while (reader.Read())
                list.Add((reader.GetInt64(0), reader.GetString(1), (IndexedKind)reader.GetInt32(2)));
            return list;
        }
    }

    /// <summary>Stores what was read from a file: the words in it and, for pictures and videos, what it shows.</summary>
    public void Store(long id, string path, string? body, float[]? vector, ReadOutcome outcome = ReadOutcome.Read)
    {
        int state = outcome switch
        {
            ReadOutcome.Read => Done,
            ReadOutcome.Failed => Failed,
            ReadOutcome.NotHere => NotHere,
            _ => Later,
        };
        lock (_gate)
        {
            using var transaction = _db.BeginTransaction();
            using (var update = _db.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = "UPDATE files SET state = $state, vector = $vector, tries = tries + $more WHERE id = $id";
                update.Parameters.AddWithValue("$state", state);
                update.Parameters.AddWithValue("$more", outcome == ReadOutcome.TooSlow ? 1 : 0);
                update.Parameters.AddWithValue("$vector", vector is null ? DBNull.Value : MemoryMarshal.AsBytes(vector.AsSpan()).ToArray());
                update.Parameters.AddWithValue("$id", id);
                update.ExecuteNonQuery();
            }
            using (var words = _db.CreateCommand())
            {
                words.Transaction = transaction;
                words.CommandText = "DELETE FROM words WHERE rowid = $id; INSERT INTO words (rowid, name, body) VALUES ($id, $name, $body);";
                words.Parameters.AddWithValue("$id", id);
                words.Parameters.AddWithValue("$name", Words(NameWords(path)));
                words.Parameters.AddWithValue("$body", body is null ? "" : Words(body.Length > 200_000 ? body[..200_000] : body));
                words.ExecuteNonQuery();
            }
            transaction.Commit();
            if (vector is not null)
                _vectors?.Add((id, vector));
        }
    }

    /// <summary>A file's name and folder as words: "IMG_2041 Holiday-2024" → "IMG 2041 Holiday 2024".</summary>
    private static string NameWords(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var folder = Path.GetFileName(Path.GetDirectoryName(path)) ?? "";
        return $"{name} {folder} {Path.GetExtension(path).TrimStart('.')}";
    }

    /// <summary>Text as the index stores and searches it: Arabic letter forms folded, separators as spaces.</summary>
    internal static string Words(string text)
    {
        var folded = AskPetal.Fold(text);
        var sb = new StringBuilder(folded.Length);
        foreach (var c in folded)
            sb.Append(char.IsLetterOrDigit(c) ? c : ' ');
        return sb.ToString();
    }

    /// <summary>Pictures and videos read before the meaning models were here wait to be read again.</summary>
    public void ReadAgainWithoutMeaning()
    {
        lock (_gate)
            Execute("UPDATE files SET state = 0 WHERE kind IN (0, 1) AND vector IS NULL");
    }

    /// <summary>Starts over: every file is read again.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            Execute("DELETE FROM words; DELETE FROM files;");
            _vectors = null;
        }
    }

    public SearchResults Search(string query, float[]? meaning, int limit = 40) =>
        new(meaning is null ? [] : SearchMeaning(meaning, limit), SearchWords(query, limit));

    private List<SearchHit> SearchWords(string query, int limit)
    {
        var terms = Words(query).Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().Take(12).ToList();
        if (terms.Count == 0)
            return [];
        lock (_gate)
        {
            // Every word (as the start of a word), else any of them.
            foreach (var joiner in new[] { " AND ", " OR " })
            {
                var match = string.Join(joiner, terms.Select(t => $"\"{t}\"*"));
                using var command = _db.CreateCommand();
                command.CommandText = """
                    SELECT f.path, f.kind, bm25(words, 4.0, 1.0) AS rank, snippet(words, 1, '«', '»', '…', 10)
                    FROM words JOIN files f ON f.id = words.rowid
                    WHERE words MATCH $match ORDER BY rank LIMIT $limit
                    """;
                command.Parameters.AddWithValue("$match", match);
                command.Parameters.AddWithValue("$limit", limit);
                using var reader = command.ExecuteReader();
                var hits = new List<SearchHit>();
                while (reader.Read())
                {
                    var snippet = reader.IsDBNull(3) ? null : reader.GetString(3);
                    hits.Add(new SearchHit(reader.GetString(0), (IndexedKind)reader.GetInt32(1), -reader.GetDouble(2), false,
                        snippet is { Length: > 0 } && snippet.Contains('«') ? snippet : null));
                }
                if (hits.Count > 0 || terms.Count == 1)
                    return hits.Where(h => File.Exists(h.Path)).ToList();
            }
            return [];
        }
    }

    /// <summary>
    /// The files whose words match the most of <paramref name="terms"/> (any of them, best first), with the
    /// words stored for each: for answering a question from what the files say.
    /// </summary>
    public IReadOnlyList<(string Path, string Body)> Mentions(IReadOnlyList<string> terms, int limit)
    {
        var words = terms.Select(Words).SelectMany(t => t.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Distinct().Take(16).ToList();
        if (words.Count == 0)
            return [];
        lock (_gate)
        {
            using var command = _db.CreateCommand();
            command.CommandText = """
                SELECT f.path, words.body FROM words JOIN files f ON f.id = words.rowid
                WHERE words MATCH $match AND length(words.body) > 0 ORDER BY bm25(words, 2.0, 1.0) LIMIT $limit
                """;
            command.Parameters.AddWithValue("$match", string.Join(" OR ", words.Select(t => $"\"{t}\"*")));
            command.Parameters.AddWithValue("$limit", limit);
            using var reader = command.ExecuteReader();
            var found = new List<(string, string)>();
            while (reader.Read())
                found.Add((reader.GetString(0), reader.GetString(1)));
            return found.Where(f => File.Exists(f.Item1)).ToList();
        }
    }

    /// <summary>
    /// Pictures and videos closest in meaning: above CLIP's chance level, and near the best match
    /// (a search for "cats" shows the cats, not every picture).
    /// </summary>
    private List<SearchHit> SearchMeaning(float[] meaning, int limit)
    {
        List<(long Id, float[] Vector)> vectors;
        lock (_gate)
            vectors = _vectors ??= LoadVectors();
        if (vectors.Count == 0)
            return [];
        var scored = vectors.Select(v => (v.Id, Score: Meaning.Similarity(meaning, v.Vector))).OrderByDescending(v => v.Score).Take(limit * 2).ToList();
        float best = scored[0].Score;
        var chosen = scored.Where(s => s.Score >= 0.24f && s.Score >= best - 0.045f).Take(limit).ToList();
        if (chosen.Count == 0)
            return [];
        var paths = new Dictionary<long, (string Path, IndexedKind Kind)>();
        lock (_gate)
        {
            using var command = _db.CreateCommand();
            command.CommandText = $"SELECT id, path, kind FROM files WHERE id IN ({string.Join(",", chosen.Select(c => c.Id))})";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                paths[reader.GetInt64(0)] = (reader.GetString(1), (IndexedKind)reader.GetInt32(2));
        }
        return chosen.Where(c => paths.ContainsKey(c.Id) && File.Exists(paths[c.Id].Path))
            .Select(c => new SearchHit(paths[c.Id].Path, paths[c.Id].Kind, c.Score, true)).ToList();
    }

    private List<(long, float[])> LoadVectors()
    {
        using var command = _db.CreateCommand();
        command.CommandText = "SELECT id, vector FROM files WHERE vector IS NOT NULL";
        using var reader = command.ExecuteReader();
        var list = new List<(long, float[])>();
        while (reader.Read())
        {
            var bytes = (byte[])reader[1];
            list.Add((reader.GetInt64(0), MemoryMarshal.Cast<byte, float>(bytes).ToArray()));
        }
        return list;
    }

    public void Dispose()
    {
        lock (_gate)
            _db.Dispose();
    }
}
