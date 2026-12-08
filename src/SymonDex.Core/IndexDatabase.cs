using Microsoft.Data.Sqlite;

namespace SymonDex.Core;

/// <summary>Owns the SQLite connection to a single repo's `.index/code.db` and all reads/writes against it.</summary>
public sealed class IndexDatabase : IDisposable
{
    private readonly SqliteConnection _connection;
    private SqliteTransaction? _transaction;

    private IndexDatabase(SqliteConnection connection)
    {
        _connection = connection;
    }

    private SqliteCommand CreateCommand()
    {
        var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        return command;
    }

    /// <summary>
    /// Runs <paramref name="work"/> in one transaction: every write inside commits together or
    /// not at all. Calls made while a transaction is already open join it.
    /// </summary>
    public void InTransaction(Action work)
    {
        if (_transaction is not null)
        {
            work();
            return;
        }

        using var transaction = _connection.BeginTransaction();
        _transaction = transaction;
        try
        {
            work();
            transaction.Commit();
        }
        finally
        {
            _transaction = null;
        }
    }

    public static string GetIndexDbPath(string repoRoot) =>
        Path.Combine(repoRoot, ".index", "code.db");

    public static IndexDatabase OpenOrCreate(string repoRoot)
    {
        if (!Directory.Exists(repoRoot))
        {
            throw new DirectoryNotFoundException($"repository path '{repoRoot}' does not exist");
        }

        var dbPath = GetIndexDbPath(repoRoot);
        var dir = Path.GetDirectoryName(dbPath)!;
        Directory.CreateDirectory(dir);

        // Pooling=False: Microsoft.Data.Sqlite pools connections by default, which can keep the
        // native file handle open after Dispose() - this repo's .index/ directory needs to be
        // deletable (rebuild, temp test fixtures) right after the connection is closed.
        var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        connection.Open();

        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys = ON;";
            pragma.ExecuteNonQuery();
        }

        using (var meta = connection.CreateCommand())
        {
            meta.CommandText = """
                CREATE TABLE IF NOT EXISTS meta (
                  key TEXT PRIMARY KEY,
                  value TEXT NOT NULL
                );
                """;
            meta.ExecuteNonQuery();
        }

        var database = new IndexDatabase(connection);
        if (database.ReadSchemaVersion() != Schema.Version)
        {
            database.Rebuild();
        }

        return database;
    }

    public void Rebuild()
    {
        using var drop = CreateCommand();
        drop.CommandText = """
            DROP TABLE IF EXISTS symbols_fts;
            DROP TABLE IF EXISTS refs;
            DROP TABLE IF EXISTS symbols;
            DROP TABLE IF EXISTS files;
            DROP TABLE IF EXISTS meta;
            """;
        drop.ExecuteNonQuery();

        using var ddl = CreateCommand();
        ddl.CommandText = Schema.Ddl;
        ddl.ExecuteNonQuery();

        using var version = CreateCommand();
        version.CommandText = """
            INSERT INTO meta (key, value) VALUES ('schema_version', $version)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        version.Parameters.AddWithValue("$version", Schema.Version.ToString());
        version.ExecuteNonQuery();
    }

    private int ReadSchemaVersion()
    {
        using var cmd = CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = 'schema_version';";
        var value = cmd.ExecuteScalar();
        return value is string text && int.TryParse(text, out var version) ? version : 0;
    }

    public IReadOnlyDictionary<string, FileRecord> GetAllFiles()
    {
        var result = new Dictionary<string, FileRecord>();
        using var cmd = CreateCommand();
        cmd.CommandText = "SELECT id, path, hash, lang, indexed_at, feeder FROM files;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var record = new FileRecord(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5));
            result[record.Path] = record;
        }

        return result;
    }

    /// <summary>Symbol identity keys grouped by repo-relative file path.</summary>
    public Dictionary<string, HashSet<string>> GetSymbolIdentities()
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        using var cmd = CreateCommand();
        cmd.CommandText = """
            SELECT f.path, s.kind, s.fqname, s.name
            FROM symbols s
            JOIN files f ON f.id = s.file_id;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var path = reader.GetString(0);
            if (!result.TryGetValue(path, out var keys))
            {
                keys = new HashSet<string>(StringComparer.Ordinal);
                result[path] = keys;
            }

            var fqName = reader.IsDBNull(2) ? null : reader.GetString(2);
            keys.Add(SymbolIdentity.Key(reader.GetString(1), fqName, reader.GetString(3)));
        }

        return result;
    }

    /// <param name="feeder">Name of the feeder that produced this file's rows.</param>
    public long UpsertFile(string path, string hash, string lang, string indexedAtIso, string feeder = "")
    {
        using var cmd = CreateCommand();
        cmd.CommandText = """
            INSERT INTO files (path, hash, lang, indexed_at, feeder) VALUES ($path, $hash, $lang, $indexedAt, $feeder)
            ON CONFLICT(path) DO UPDATE SET hash = excluded.hash, lang = excluded.lang,
                indexed_at = excluded.indexed_at, feeder = excluded.feeder
            RETURNING id;
            """;
        cmd.Parameters.AddWithValue("$path", path);
        cmd.Parameters.AddWithValue("$hash", hash);
        cmd.Parameters.AddWithValue("$lang", lang);
        cmd.Parameters.AddWithValue("$indexedAt", indexedAtIso);
        cmd.Parameters.AddWithValue("$feeder", feeder);
        return (long)cmd.ExecuteScalar()!;
    }

    public void DeleteFile(string path)
    {
        using var cmd = CreateCommand();
        cmd.CommandText = "DELETE FROM files WHERE path = $path;";
        cmd.Parameters.AddWithValue("$path", path);
        cmd.ExecuteNonQuery();
    }

    public void ReplaceSymbolsAndRefs(long fileId, IReadOnlyList<SymbolRow> symbols, IReadOnlyList<RefRow> refs) =>
        InTransaction(() => ReplaceSymbolsAndRefsCore(fileId, symbols, refs));

    private void ReplaceSymbolsAndRefsCore(long fileId, IReadOnlyList<SymbolRow> symbols, IReadOnlyList<RefRow> refs)
    {
        using (var deleteSymbols = CreateCommand())
        {
            deleteSymbols.CommandText = "DELETE FROM symbols WHERE file_id = $fileId;";
            deleteSymbols.Parameters.AddWithValue("$fileId", fileId);
            deleteSymbols.ExecuteNonQuery();
        }

        DeleteRefs(fileId);

        foreach (var symbol in symbols)
        {
            using var insert = CreateCommand();
            insert.CommandText = """
                INSERT OR IGNORE INTO symbols (name, fqname, kind, signature, doc, file_id, start_line, end_line, container)
                VALUES ($name, $fqname, $kind, $signature, $doc, $fileId, $startLine, $endLine, $container);
                """;
            insert.Parameters.AddWithValue("$name", symbol.Name);
            insert.Parameters.AddWithValue("$fqname", (object?)symbol.FqName ?? DBNull.Value);
            insert.Parameters.AddWithValue("$kind", symbol.Kind);
            insert.Parameters.AddWithValue("$signature", (object?)symbol.Signature ?? DBNull.Value);
            insert.Parameters.AddWithValue("$doc", (object?)symbol.Doc ?? DBNull.Value);
            insert.Parameters.AddWithValue("$fileId", fileId);
            insert.Parameters.AddWithValue("$startLine", symbol.StartLine);
            insert.Parameters.AddWithValue("$endLine", symbol.EndLine);
            insert.Parameters.AddWithValue("$container", (object?)symbol.Container ?? DBNull.Value);
            insert.ExecuteNonQuery();
        }

        InsertRefs(fileId, refs);
    }

    private void DeleteRefs(long fileId)
    {
        using var deleteRefs = CreateCommand();
        deleteRefs.CommandText = "DELETE FROM refs WHERE file_id = $fileId;";
        deleteRefs.Parameters.AddWithValue("$fileId", fileId);
        deleteRefs.ExecuteNonQuery();
    }

    private void InsertRefs(long fileId, IReadOnlyList<RefRow> refs)
    {
        foreach (var reference in refs)
        {
            using var insert = CreateCommand();
            insert.CommandText = """
                INSERT OR IGNORE INTO refs (symbol_fqname, file_id, line, kind)
                VALUES ($fqname, $fileId, $line, $kind);
                """;
            insert.Parameters.AddWithValue("$fqname", reference.SymbolFqName);
            insert.Parameters.AddWithValue("$fileId", fileId);
            insert.Parameters.AddWithValue("$line", reference.Line);
            insert.Parameters.AddWithValue("$kind", reference.Kind);
            insert.ExecuteNonQuery();
        }
    }

    public void ReplaceRefs(long fileId, IReadOnlyList<RefRow> refs) =>
        InTransaction(() =>
        {
            DeleteRefs(fileId);
            InsertRefs(fileId, refs);
        });

    /// <summary>Whether the file is in the index, with or without symbols.</summary>
    public bool HasFile(string repoRelativeFilePath)
    {
        using var cmd = CreateCommand();
        cmd.CommandText = "SELECT 1 FROM files WHERE path = $path LIMIT 1;";
        cmd.Parameters.AddWithValue("$path", repoRelativeFilePath);
        return cmd.ExecuteScalar() is not null;
    }

    public IReadOnlyList<SymbolRecord> Outline(string repoRelativeFilePath)
    {
        using var cmd = CreateCommand();
        cmd.CommandText = """
            SELECT s.id, s.name, s.fqname, s.kind, s.signature, s.doc, f.path, s.start_line, s.end_line, s.container
            FROM symbols s
            JOIN files f ON f.id = s.file_id
            WHERE f.path = $path
            ORDER BY s.start_line;
            """;
        cmd.Parameters.AddWithValue("$path", repoRelativeFilePath);
        return ReadSymbols(cmd);
    }

    public IReadOnlyList<RefRecord> AllRefs()
    {
        using var cmd = CreateCommand();
        cmd.CommandText = """
            SELECT r.symbol_fqname, r.kind, f.path, r.line
            FROM refs r
            JOIN files f ON f.id = r.file_id
            ORDER BY f.path, r.line, r.kind, r.symbol_fqname;
            """;
        var results = new List<RefRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(new RefRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt32(3)));
        }

        return results;
    }

    public IReadOnlyList<SymbolRecord> Find(string query, string? kind, int limit)
    {
        using var cmd = CreateCommand();
        cmd.CommandText = $"""
            SELECT s.id, s.name, s.fqname, s.kind, s.signature, s.doc, f.path, s.start_line, s.end_line, s.container
            {FindFromWhere(query, kind, cmd)}
            ORDER BY f.path, s.start_line
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit + 1); // fetch one extra to detect truncation
        return ReadSymbols(cmd);
    }

    /// <summary>Total number of symbols <see cref="Find"/> matches, with no limit.</summary>
    public int CountFind(string query, string? kind)
    {
        using var cmd = CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) {FindFromWhere(query, kind, cmd)};";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    // Shared by Find and CountFind so the count can never disagree with the rows. Binds its parameters.
    private static string FindFromWhere(string query, string? kind, SqliteCommand cmd)
    {
        var kindFilter = kind is null ? "" : "AND s.kind = $kind ";
        var ftsQuery = EscapeFtsQuery(query);
        var ftsClause = ftsQuery is null
            ? ""
            : "OR s.id IN (SELECT rowid FROM symbols_fts WHERE symbols_fts MATCH $ftsQuery)";
        cmd.Parameters.AddWithValue("$like", $"%{EscapeLike(query)}%");
        if (ftsQuery is not null)
        {
            cmd.Parameters.AddWithValue("$ftsQuery", ftsQuery);
        }

        if (kind is not null)
        {
            cmd.Parameters.AddWithValue("$kind", kind);
        }

        return $"""
            FROM symbols s
            JOIN files f ON f.id = s.file_id
            WHERE (s.name LIKE $like ESCAPE '\' OR s.fqname LIKE $like ESCAPE '\'
                {ftsClause})
            {kindFilter}
            """;
    }

    /// <summary>
    /// Distinct symbol keys for a query. An exact <c>fqname</c> match wins.
    /// Otherwise the keys are the exact <c>name</c> matches plus, for a qualified C# query,
    /// dotted-suffix matches of the fqname with its return type removed. Parameters on that
    /// form are optional. Tree-sitter rows have a null <c>fqname</c> and match by name only.
    /// </summary>
    public IReadOnlyList<string> ResolveSymbolCandidates(string? nameOrFqName)
    {
        if (string.IsNullOrEmpty(nameOrFqName))
        {
            return [];
        }

        var byFqName = ReadKeys("""
            SELECT DISTINCT fqname AS key
            FROM symbols
            WHERE fqname = $exact
            ORDER BY key;
            """, nameOrFqName);
        if (byFqName.Count > 0)
        {
            return byFqName;
        }

        var simple = SymbolNames.SimpleName(nameOrFqName);
        var qualified = SymbolNames.IsQualifiedQuery(nameOrFqName);
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (name, fqname) in ReadResolutionRows(nameOrFqName, simple, qualified))
        {
            if (string.Equals(name, nameOrFqName, StringComparison.Ordinal)
                || (qualified && SymbolNames.Matches(nameOrFqName, fqname)))
            {
                keys.Add(fqname ?? name);
            }
        }

        return keys.ToArray();
    }

    private List<(string Name, string? FqName)> ReadResolutionRows(string exact, string simple, bool includeConstructors)
    {
        using var cmd = CreateCommand();
        var ctorClause = includeConstructors ? "OR name = '.ctor'" : "";
        cmd.CommandText = $"""
            SELECT DISTINCT name, fqname
            FROM symbols
            WHERE name = $exact OR name = $simple
            {ctorClause};
            """;
        cmd.Parameters.AddWithValue("$exact", exact);
        cmd.Parameters.AddWithValue("$simple", simple);
        var results = new List<(string Name, string? FqName)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        }

        return results;
    }

    private List<string> ReadKeys(string sql, string exact)
    {
        using var cmd = CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$exact", exact);
        var results = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(reader.GetString(0));
        }

        return results;
    }

    public IReadOnlyList<RefRecord> RefsFor(string? symbolFqNameOrName, IReadOnlyCollection<string>? kindFilter, int limit)
    {
        // A missing symbol (tree-sitter rows with no fqname, or a resolution miss) is an empty
        // result. Binding null as the key makes Microsoft.Data.Sqlite throw "Value must be set."
        if (string.IsNullOrEmpty(symbolFqNameOrName))
        {
            return [];
        }

        using var cmd = CreateCommand();
        cmd.CommandText = $"""
            SELECT r.symbol_fqname, r.kind, f.path, r.line
            {RefsFromWhere(symbolFqNameOrName, kindFilter, cmd)}
            ORDER BY f.path, r.line, r.kind
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit + 1);

        var results = new List<RefRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(new RefRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt32(3)));
        }

        return results;
    }

    /// <summary>Total number of rows <see cref="RefsFor"/> matches, with no limit.</summary>
    public int CountRefsFor(string? symbolFqNameOrName, IReadOnlyCollection<string>? kindFilter)
    {
        if (string.IsNullOrEmpty(symbolFqNameOrName))
        {
            return 0;
        }

        using var cmd = CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) {RefsFromWhere(symbolFqNameOrName, kindFilter, cmd)};";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static string RefsFromWhere(string key, IReadOnlyCollection<string>? kindFilter, SqliteCommand cmd)
    {
        var kindClause = "";
        if (kindFilter is { Count: > 0 })
        {
            kindClause = $"AND r.kind IN ({string.Join(", ", kindFilter.Select((_, i) => $"$kind{i}"))}) ";
            var i = 0;
            foreach (var k in kindFilter)
            {
                cmd.Parameters.AddWithValue($"$kind{i}", k);
                i++;
            }
        }

        cmd.Parameters.AddWithValue("$key", key);
        return $"""
            FROM refs r
            JOIN files f ON f.id = r.file_id
            WHERE r.symbol_fqname = $key
            {kindClause}
            """;
    }

    private static IReadOnlyList<SymbolRecord> ReadSymbols(SqliteCommand cmd)
    {
        var results = new List<SymbolRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(new SymbolRecord(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetString(6),
                reader.GetInt32(7),
                reader.GetInt32(8),
                reader.IsDBNull(9) ? null : reader.GetString(9)));
        }

        return results;
    }

    private static string EscapeLike(string text) =>
        text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    // Null when FTS cannot treat the query as a literal phrase: LIKE metacharacters, and
    // FTS operators (*, -, :, parentheses). The tokenizer drops them, so "a%b" is the phrase
    // a b and "_processor" is the prefix processor. LIKE matches those queries literally.
    private static string? EscapeFtsQuery(string query)
    {
        if (query.IndexOfAny(['\\', '%', '_', '*', '-', ':', '(', ')']) >= 0)
        {
            return null;
        }

        var escaped = query.Replace("\"", "\"\"");
        return $"\"{escaped}\"*";
    }

    public void Dispose()
    {
        _connection.Dispose();
    }
}
