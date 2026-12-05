using Npgsql;

namespace NetAnything.Tests;

/// <summary>
/// Runs only where a PostgreSQL server is given: NETANYTHING_TEST_POSTGRES holds the connection string of a database
/// the test may fill and empty. The CI job on Linux starts one.
/// </summary>
public sealed class PostgresFactAttribute : FactAttribute
{
    public const string Variable = "NETANYTHING_TEST_POSTGRES";

    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
        {
            Skip = $"{Variable} is not set; it names a PostgreSQL database for this test.";
        }
    }
}

/// <summary>A PostgreSQL database is read like the others: every table of the app, row by row, keyed by primary key.</summary>
public class PostgresTests
{
    private static void Execute(string connectionString, string sql)
    {
        using var connection = new NpgsqlConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [PostgresFact]
    public void What_a_step_leaves_in_a_PostgreSQL_database_is_read_row_by_row()
    {
        var connectionString = Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable)!;
        Execute(connectionString, """
            DROP SCHEMA IF EXISTS audit CASCADE;
            DROP TABLE IF EXISTS "Orders", notes, "__EFMigrationsHistory";
            CREATE SCHEMA audit;
            CREATE TABLE "Orders" ("Id" int PRIMARY KEY, "Total" numeric(10,2), "PlacedAt" timestamp, "Tags" text[], "Paid" boolean, "Extra" jsonb, "Key" uuid, "Blob" bytea, "Sizes" int[]);
            CREATE TABLE notes (text text);
            CREATE TABLE audit.entries (id int PRIMARY KEY, what text);
            CREATE TABLE "__EFMigrationsHistory" ("MigrationId" text PRIMARY KEY);
            INSERT INTO "Orders" VALUES (1, 12.50, '2024-05-06 07:08:09', '{red,big}', true, '{"gift": true}', '3c0b9475-0d5a-44a8-bc82-49f17d026651', '\x0102', '{1,NULL}');
            INSERT INTO "__EFMigrationsHistory" VALUES ('20240101_Init');
            """);
        var config = new Config(Start: new StartConfig("dotnet"), Databases: [new DatabaseConfig("shop", "postgres", PostgresFactAttribute.Variable)]);
        var databases = new Databases(config, appEnvironment: null, repoDirectory: ".");

        var start = databases.Read();
        Execute(connectionString, """
            UPDATE "Orders" SET "Total" = 15, "Tags" = '{"a,b",""}' WHERE "Id" = 1;
            INSERT INTO "Orders" ("Id", "Paid") VALUES (2, false);
            INSERT INTO notes VALUES ('first'), ('first');
            INSERT INTO audit.entries VALUES (1, 'order 1 changed');
            """);
        var changes = Databases.Changes(start, databases.Read());

        Assert.Equal(
            [
                "shop.Orders columns: Blob, Extra, Id, Key, Paid, PlacedAt, Sizes, Tags, Total",
                "shop.Orders + Blob=0x0102, Extra={\"gift\": true}, Id=1, Key=3c0b9475-0d5a-44a8-bc82-49f17d026651, Paid=True, PlacedAt=2024-05-06T07:08:09.0000000, Sizes={1,NULL}, Tags={red,big}, Total=12.50",
                "shop.audit.entries columns: id, what",
                "shop.notes columns: text",
            ],
            Databases.Changes(Databases.Empty, start));
        Assert.Equal(
            [
                "shop.Orders + Blob=NULL, Extra=NULL, Id=2, Key=NULL, Paid=False, PlacedAt=NULL, Sizes=NULL, Tags=NULL, Total=NULL",
                "shop.Orders ~ Id=1 | Tags: {red,big} -> {\"a,b\",\"\"}, Total: 12.50 -> 15.00",
                "shop.audit.entries + id=1, what=order 1 changed",
                "shop.notes + text=first",
                "shop.notes + text=first",
            ],
            changes);
    }
}
