using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace NetAnything;

/// <param name="Provider">"sqlserver", "sqlite" or "postgres".</param>
/// <param name="ConnectionStringVariable">Name of the environment variable holding the connection string; the string itself is never stored.</param>
public sealed record DatabaseConfig(string Name, string Provider, string ConnectionStringVariable);

/// <summary>
/// Reads test databases so that what a request leaves behind can be compared. Read-only: the tool never
/// writes to or deletes from a database; resetting it is the user's command.
/// </summary>
public sealed partial class Databases
{
    private sealed record Table(string[] Columns, string[] KeyColumns, List<string[]> Rows);

    private readonly List<(string Name, Func<DbConnection> Open, Func<DbConnection, IEnumerable<(string Table, Table Data)>> Tables)> _sources = [];

    /// <summary>All rows of all tables, keyed by "database.table".</summary>
    public sealed class State
    {
        internal Dictionary<string, object> Tables { get; } = new(StringComparer.Ordinal);
    }

    public static State Empty { get; } = new();

    public bool Any => _sources.Count > 0;

    public Databases(Config config, IReadOnlyDictionary<string, string>? appEnvironment, string repoDirectory)
    {
        foreach (var database in config.Databases ?? [])
        {
            var variable = database.ConnectionStringVariable;
            if (new[] { config.Start?.Environment, config.ResetDatabase?.Environment }.Any(environment => environment?.ContainsKey(variable) == true))
            {
                // config.json is committed, and a connection string usually carries a password.
                throw new ToolException($"{variable} must not be set in {Workspace.FolderName}/config.json, which is committed. Set it in the environment you run the tool in.");
            }

            var connectionString = appEnvironment?.GetValueOrDefault(variable) ?? Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new ToolException($"The environment variable {variable} is not set; it must hold the connection string of the test database '{database.Name}'.");
            }

            try
            {
                switch (database.Provider.ToLowerInvariant())
                {
                    case "sqlite":
                        var sqlite = new SqliteConnectionStringBuilder(connectionString);
                        if (sqlite.Mode == SqliteOpenMode.Memory || sqlite.DataSource.Contains(":memory:", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new ToolException($"The database '{database.Name}' is in memory; the tool could only open its own empty copy.");
                        }

                        // The app resolves a relative path against its own working directory, so the tool must too.
                        sqlite.DataSource = Path.GetFullPath(Path.Combine(repoDirectory, config.Start?.WorkingDirectory ?? ".", sqlite.DataSource));
                        // No pooling: a pooled handle would keep the file locked while the reset command replaces it.
                        sqlite.Pooling = false;
                        sqlite.Mode = SqliteOpenMode.ReadOnly;
                        var sqliteText = sqlite.ToString();
                        _sources.Add((database.Name, () => new SqliteConnection(sqliteText), ReadSqlite));
                        break;
                    case "sqlserver":
                        var sqlServer = new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ToString();
                        _sources.Add((database.Name, () => new SqlConnection(sqlServer), ReadSqlServer));
                        break;
                    case "postgres" or "postgresql":
                        var postgres = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ToString();
                        _sources.Add((database.Name, () => new NpgsqlConnection(postgres), ReadPostgres));
                        break;
                    default:
                        throw new ToolException($"Database provider '{database.Provider}' is not supported; use \"sqlserver\", \"postgres\" or \"sqlite\".");
                }
            }
            catch (ArgumentException)
            {
                // The message of the original error can quote the connection string; this one does not.
                throw new ToolException($"The connection string in {variable} is not valid for provider '{database.Provider}'.");
            }
        }
    }

    public State Read()
    {
        var state = new State();
        foreach (var (name, open, tables) in _sources)
        {
            try
            {
                using var connection = open();
                connection.Open();
                foreach (var (table, data) in tables(connection))
                {
                    state.Tables[$"{name}.{table}"] = data;
                }
            }
            catch (Exception error) when (error is DbException or InvalidOperationException or OverflowException or FormatException or InvalidCastException)
            {
                throw new ToolException($"The database '{name}' could not be read ({error.GetType().Name}): {error.Message} If the app answers but its database is missing, look at the app's start-up log.");
            }
        }

        return state;
    }

    /// <summary>
    /// One line per row added (+), removed (-) or changed (~) between two states, and one line for a table
    /// that appeared or whose columns changed. Columns are listed by name, so their order in the table does not matter.
    /// </summary>
    public static IReadOnlyList<string> Changes(State before, State after)
    {
        var lines = new List<string>();
        foreach (var name in before.Tables.Keys.Union(after.Tables.Keys).Order(StringComparer.Ordinal))
        {
            var old = (Table?)before.Tables.GetValueOrDefault(name);
            var now = (Table?)after.Tables.GetValueOrDefault(name);
            var oldColumns = old is null ? null : string.Join(", ", old.Columns.Order(StringComparer.Ordinal));
            var newColumns = now is null ? null : string.Join(", ", now.Columns.Order(StringComparer.Ordinal));
            if (oldColumns != newColumns)
            {
                lines.Add(old is null ? $"{name} columns: {newColumns}" : $"{name} columns: {oldColumns} -> {newColumns ?? "(table removed)"}");
            }

            var oldRows = Keyed(old);
            var newRows = Keyed(now);
            lines.AddRange(newRows.Where(row => !oldRows.ContainsKey(row.Key)).Select(row => $"{name} + {Describe(row.Value)}"));
            lines.AddRange(oldRows.Where(row => !newRows.ContainsKey(row.Key)).Select(row => $"{name} - {Describe(row.Value)}"));
            foreach (var (key, row) in newRows)
            {
                if (oldRows.TryGetValue(key, out var previous) && !previous.SequenceEqual(row))
                {
                    var changed = row.Where(cell => previous.GetValueOrDefault(cell.Key) != cell.Value)
                        .Select(cell => $"{cell.Key}: {previous.GetValueOrDefault(cell.Key, "(no column)")} -> {cell.Value}");
                    lines.Add($"{name} ~ {key} | {string.Join(", ", changed)}");
                }
            }
        }

        return lines;
    }

    /// <summary>
    /// Replaces every GUID in the database lines of a run by a number given at its first appearance.
    /// A generated key differs on every run, but which rows share it, and which row a later step touches, stays comparable.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<string>> NumberGuids(IReadOnlyList<IReadOnlyList<string>> steps)
    {
        // Numbers count per column, so that a value appearing in one column cannot renumber the keys of another.
        var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var perColumn = new Dictionary<string, int>(StringComparer.Ordinal);
        return
        [
            .. steps.Select(lines => (IReadOnlyList<string>)
            [
                // Ordered by everything except the keys themselves, so that the numbering does not follow random key order.
                .. lines.OrderBy(line => Guid().Replace(line, "<GUID>"), StringComparer.Ordinal)
                    .Select(line => Guid().Replace(line, match =>
                    {
                        if (!labels.TryGetValue(match.Value, out var label))
                        {
                            var column = $"{line.Split(' ', 2)[0]}.{ColumnName().Matches(line[..match.Index]).LastOrDefault()?.Groups[1].Value}";
                            perColumn[column] = perColumn.GetValueOrDefault(column) + 1;
                            labels[match.Value] = label = $"<GUID {column}#{perColumn[column]}>";
                        }

                        return label;
                    })),
            ]),
        ];
    }

    /// <summary>One culture-independent text form per value. Values that are different must not look the same.</summary>
    public static string Render(object value) => value switch
    {
        DBNull => "NULL",
        DateTime date => date.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture),
        DateTimeOffset date => date.ToString("yyyy-MM-ddTHH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture),
        byte[] bytes => "0x" + Convert.ToHexString(bytes),
        string text when text == "NULL" => "\"NULL\"",
        string text => text.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n"),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    // Rows are matched by primary key; a table without one is matched by whole rows, numbered when they repeat.
    private static Dictionary<string, SortedDictionary<string, string>> Keyed(Table? table)
    {
        var rows = new Dictionary<string, SortedDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var values in table?.Rows ?? [])
        {
            var row = new SortedDictionary<string, string>(StringComparer.Ordinal);
            for (var index = 0; index < table!.Columns.Length; index++)
            {
                row[table.Columns[index]] = values[index];
            }

            IEnumerable<string> keyColumns = table.KeyColumns.Length > 0 ? table.KeyColumns.Order(StringComparer.Ordinal) : row.Keys;
            var key = string.Join(", ", keyColumns.Select(column => $"{column}={row[column]}"));
            var unique = key;
            for (var copy = 2; !rows.TryAdd(unique, row); copy++)
            {
                unique = $"{key} (#{copy})";
            }
        }

        return rows;
    }

    private static string Describe(SortedDictionary<string, string> row) => string.Join(", ", row.Select(cell => $"{cell.Key}={cell.Value}"));

    private static IEnumerable<(string Table, Table Data)> ReadSqlite(DbConnection connection)
    {
        foreach (var table in Query(connection, "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsHistory' ORDER BY name").Rows.Select(row => row[0]).ToList())
        {
            var quoted = "\"" + table.Replace("\"", "\"\"") + "\"";
            var info = Query(connection, $"PRAGMA table_info({quoted})");
            var keys = info.Rows.Where(row => row[5] != "0").Select(row => row[1]).ToArray();
            var data = Query(connection, $"SELECT * FROM {quoted}");
            yield return (table, new Table(data.Columns, keys, data.Rows));
        }
    }

    private static IEnumerable<(string Table, Table Data)> ReadSqlServer(DbConnection connection)
    {
        var tables = Query(connection, "SELECT TABLE_SCHEMA, TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'BASE TABLE' AND TABLE_NAME <> '__EFMigrationsHistory' ORDER BY TABLE_SCHEMA, TABLE_NAME").Rows;
        var keys = Query(connection, """
            SELECT k.TABLE_SCHEMA, k.TABLE_NAME, k.COLUMN_NAME
            FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS c
            JOIN INFORMATION_SCHEMA.KEY_COLUMN_USAGE k ON k.CONSTRAINT_SCHEMA = c.CONSTRAINT_SCHEMA AND k.CONSTRAINT_NAME = c.CONSTRAINT_NAME
            WHERE c.CONSTRAINT_TYPE = 'PRIMARY KEY'
            """).Rows;
        foreach (var table in tables)
        {
            var quoted = $"[{table[0].Replace("]", "]]")}].[{table[1].Replace("]", "]]")}]";
            var data = Query(connection, $"SELECT * FROM {quoted}");
            var keyColumns = keys.Where(key => key[0] == table[0] && key[1] == table[1]).Select(key => key[2]).ToArray();
            yield return (table[0] == "dbo" ? table[1] : $"{table[0]}.{table[1]}", new Table(data.Columns, keyColumns, data.Rows));
        }
    }

    private static IEnumerable<(string Table, Table Data)> ReadPostgres(DbConnection connection)
    {
        const string ownTables = "table_schema NOT IN ('pg_catalog', 'information_schema')";
        var tables = Query(connection, $"SELECT table_schema, table_name FROM information_schema.tables WHERE table_type = 'BASE TABLE' AND {ownTables} AND table_name <> '__EFMigrationsHistory' ORDER BY table_schema, table_name").Rows;
        // From the catalog: information_schema shows the constraints only to a role that may change the table.
        var keys = Query(connection, """
            SELECT n.nspname, c.relname, a.attname
            FROM pg_constraint k
            JOIN pg_class c ON c.oid = k.conrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_attribute a ON a.attrelid = k.conrelid AND a.attnum = ANY (k.conkey)
            WHERE k.contype = 'p'
            """).Rows;
        var arrays = Query(connection, $"SELECT table_schema, table_name, column_name FROM information_schema.columns WHERE data_type = 'ARRAY' AND {ownTables}").Rows;
        foreach (var table in tables)
        {
            var quoted = $"{Quoted(table[0])}.{Quoted(table[1])}";
            // An array is read in the server's own text form, which tells {"a,b"} from {a,b} and holds NULL items.
            var asText = string.Concat(arrays.Where(array => array[0] == table[0] && array[1] == table[1]).Select(array => $", {Quoted(array[2])}::text AS {Quoted(array[2])}"));
            var data = Query(connection, $"SELECT *{asText} FROM {quoted}");
            var keyColumns = keys.Where(key => key[0] == table[0] && key[1] == table[1]).Select(key => key[2]).ToArray();
            yield return (table[0] == "public" ? table[1] : $"{table[0]}.{table[1]}", new Table(data.Columns, keyColumns, data.Rows));
        }

        static string Quoted(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
    }

    private static (string[] Columns, List<string[]> Rows) Query(DbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        // A column that is selected again (an array, as text) is read where it stands last; its first form is never asked for.
        var read = Enumerable.Range(0, names.Length).Where(index => Array.IndexOf(names, names[index]) == index).Select(index => Array.LastIndexOf(names, names[index])).ToArray();
        var columns = read.Select(index => names[index]).ToArray();
        var rows = new List<string[]>();
        while (reader.Read())
        {
            rows.Add([.. read.Select(index => Render(reader.GetValue(index)))]);
        }

        return (columns, rows);
    }

    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex Guid();

    [GeneratedRegex(@"(\w+)(?:=|: )")]
    private static partial Regex ColumnName();
}
