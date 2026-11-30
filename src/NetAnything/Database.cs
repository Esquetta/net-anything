using System.Data.Common;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;

namespace NetAnything;

/// <param name="Provider">"sqlserver" or "sqlite".</param>
/// <param name="ConnectionStringVariable">Name of the environment variable holding the connection string; the string itself is never stored.</param>
public sealed record DatabaseConfig(string Name, string Provider, string ConnectionStringVariable);

/// <summary>
/// Reads test databases so that what a request leaves behind can be compared. Read-only: the tool never
/// writes to or deletes from a database; resetting it is the user's command.
/// </summary>
public sealed class Databases
{
    private sealed record Table(string[] Columns, string[] KeyColumns, List<string[]> Rows);

    private readonly List<(string Name, Func<DbConnection> Open, bool IsSqlite)> _sources = [];

    /// <summary>All rows of all tables, keyed by "database.table".</summary>
    public sealed class State
    {
        internal Dictionary<string, object> Tables { get; } = new(StringComparer.Ordinal);
    }

    public static State Empty { get; } = new();

    public bool Any => _sources.Count > 0;

    public Databases(Config config, IReadOnlyDictionary<string, string>? appEnvironment)
    {
        foreach (var database in config.Databases ?? [])
        {
            var connectionString = appEnvironment?.GetValueOrDefault(database.ConnectionStringVariable)
                ?? config.Start.Environment?.GetValueOrDefault(database.ConnectionStringVariable)
                ?? Environment.GetEnvironmentVariable(database.ConnectionStringVariable);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new ToolException($"The environment variable {database.ConnectionStringVariable} is not set; it must hold the connection string of the test database '{database.Name}'.");
            }

            switch (database.Provider.ToLowerInvariant())
            {
                case "sqlite":
                    // No pooling: a pooled handle would keep the file locked while the reset command replaces it.
                    var sqlite = new SqliteConnectionStringBuilder(connectionString) { Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString();
                    _sources.Add((database.Name, () => new SqliteConnection(sqlite), true));
                    break;
                case "sqlserver":
                    var sqlServer = new SqlConnectionStringBuilder(connectionString) { Pooling = false, ApplicationIntent = ApplicationIntent.ReadOnly }.ToString();
                    _sources.Add((database.Name, () => new SqlConnection(sqlServer), false));
                    break;
                default:
                    throw new ToolException($"Database provider '{database.Provider}' is not supported; use \"sqlserver\" or \"sqlite\".");
            }
        }
    }

    public State Read()
    {
        var state = new State();
        foreach (var (name, open, isSqlite) in _sources)
        {
            try
            {
                using var connection = open();
                connection.Open();
                foreach (var (table, data) in isSqlite ? ReadSqlite(connection) : ReadSqlServer(connection))
                {
                    state.Tables[$"{name}.{table}"] = data;
                }
            }
            catch (DbException error)
            {
                throw new ToolException($"The database '{name}' could not be read: {error.Message}");
            }
        }

        return state;
    }

    /// <summary>One line per row added (+), removed (-) or changed (~) between two states.</summary>
    public static IReadOnlyList<string> Changes(State before, State after)
    {
        var lines = new List<string>();
        foreach (var name in before.Tables.Keys.Union(after.Tables.Keys).Order(StringComparer.Ordinal))
        {
            var old = (Table?)before.Tables.GetValueOrDefault(name);
            var now = (Table?)after.Tables.GetValueOrDefault(name);
            var oldRows = Keyed(old);
            var newRows = Keyed(now);
            lines.AddRange(newRows.Where(row => !oldRows.ContainsKey(row.Key)).Select(row => $"{name} + {Describe(now!.Columns, row.Value)}"));
            lines.AddRange(oldRows.Where(row => !newRows.ContainsKey(row.Key)).Select(row => $"{name} - {Describe(old!.Columns, row.Value)}"));
            foreach (var (key, row) in newRows)
            {
                if (oldRows.TryGetValue(key, out var previous) && !previous.SequenceEqual(row))
                {
                    var changed = now!.Columns.Select((column, index) => (column, index))
                        .Where(cell => Array.IndexOf(old!.Columns, cell.column) is var at && (at < 0 || previous[at] != row[cell.index]))
                        .Select(cell => $"{cell.column}: {(Array.IndexOf(old!.Columns, cell.column) is var at and >= 0 ? previous[at] : "(no column)")} -> {row[cell.index]}");
                    lines.Add($"{name} ~ {key} | {string.Join(", ", changed)}");
                }
            }
        }

        return lines;
    }

    // Rows are matched by primary key; a table without one is matched by whole rows, numbered when they repeat.
    private static Dictionary<string, string[]> Keyed(Table? table)
    {
        var rows = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var row in table?.Rows ?? [])
        {
            var keyColumns = table!.KeyColumns.Length > 0 ? table.KeyColumns : table.Columns;
            var key = string.Join(", ", keyColumns.Select(column => $"{column}={row[Array.IndexOf(table.Columns, column)]}"));
            var unique = key;
            for (var copy = 2; !rows.TryAdd(unique, row); copy++)
            {
                unique = $"{key} (#{copy})";
            }
        }

        return rows;
    }

    private static string Describe(string[] columns, string[] row) => string.Join(", ", columns.Zip(row, (column, value) => $"{column}={value}"));

    private static IEnumerable<(string Table, Table Data)> ReadSqlite(DbConnection connection)
    {
        foreach (var table in Query(connection, "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsHistory' ORDER BY name").Rows.Select(row => row[0]).ToList())
        {
            var quoted = "\"" + table.Replace("\"", "\"\"") + "\"";
            var info = Query(connection, $"PRAGMA table_info({quoted})");
            var keys = info.Rows.Where(row => row[5] != "0").OrderBy(row => int.Parse(row[5], CultureInfo.InvariantCulture)).Select(row => row[1]).ToArray();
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
            ORDER BY k.ORDINAL_POSITION
            """).Rows;
        foreach (var table in tables)
        {
            var quoted = $"[{table[0].Replace("]", "]]")}].[{table[1].Replace("]", "]]")}]";
            var data = Query(connection, $"SELECT * FROM {quoted}");
            var keyColumns = keys.Where(key => key[0] == table[0] && key[1] == table[1]).Select(key => key[2]).ToArray();
            yield return (table[0] == "dbo" ? table[1] : $"{table[0]}.{table[1]}", new Table(data.Columns, keyColumns, data.Rows));
        }
    }

    private static (string[] Columns, List<string[]> Rows) Query(DbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        var rows = new List<string[]>();
        while (reader.Read())
        {
            rows.Add([.. Enumerable.Range(0, reader.FieldCount).Select(index => Render(reader.GetValue(index)))]);
        }

        return (columns, rows);
    }

    // One culture-independent text form per value, so that a stored value compares the same on every machine.
    private static string Render(object value) => value switch
    {
        DBNull => "NULL",
        DateTime date => date.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture),
        DateTimeOffset date => date.ToString("yyyy-MM-ddTHH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture),
        byte[] bytes => "0x" + Convert.ToHexString(bytes),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => (value.ToString() ?? "").ReplaceLineEndings("\\n"),
    };
}
