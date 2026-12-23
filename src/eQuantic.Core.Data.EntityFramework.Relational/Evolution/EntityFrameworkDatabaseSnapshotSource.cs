using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using eQuantic.Core.Data.Evolution;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace eQuantic.Core.Data.EntityFramework.Relational.Evolution;

/// <summary>
///     Describes both sides of a drift check for an Entity Framework model: the tables it maps, as it says they
///     should be, and those same tables as the database actually has them.
///     <para>
///         This is the one question Entity Framework does not answer for itself. Its history table records which
///         migrations <em>ran</em>; <c>has-pending-model-changes</c> compares the model to the migrations. Neither
///         looks at the schema, so neither can report a column altered by hand on staging, a migration that stopped
///         halfway, or an environment restored from a backup older than the last release. Only looking answers
///         those, and this looks.
///     </para>
///     <para>
///         Generating migrations is deliberately not here: Entity Framework already does that, from the same model,
///         and better than a second generator could. What is added is the part it leaves out.
///     </para>
/// </summary>
public sealed partial class EntityFrameworkDatabaseSnapshotSource(DbContext context) : IDatabaseSnapshotSource
{
    /// <summary>
    ///     How each provider is asked what it holds. Each query returns the same seven values in order — schema, whether
    ///     it is the connection's own, table, column, type, nullability, collation — and spells the type the way its own provider
    ///     spells it in DDL, which is also how Entity Framework spells a column's store type. That alignment is the
    ///     whole reason a healthy schema compares silently.
    /// </summary>
    private static readonly Dictionary<string, string> Catalogues = new(StringComparer.Ordinal)
    {
        [PostgreSql] =
            """
            SELECT n.nspname, n.nspname = current_schema(), c.relname, a.attname,
                   format_type(a.atttypid, a.atttypmod), NOT a.attnotnull, l.collname
            FROM pg_attribute a
            JOIN pg_class c ON c.oid = a.attrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_collation l ON l.oid = a.attcollation
            WHERE n.nspname NOT IN ('pg_catalog', 'information_schema') AND c.relkind IN ('r', 'p')
              AND a.attnum > 0 AND NOT a.attisdropped
            """,
        [PomeloMySql] = MySqlCatalogue,
        [MicrotingMySql] = MySqlCatalogue,
        [SqlServer] =
            """
            SELECT s.name, CAST(IIF(s.name = SCHEMA_NAME(), 1, 0) AS bit), t.name, c.name,
                   CASE WHEN ty.name = 'timestamp' THEN 'rowversion' ELSE ty.name END + CASE
                       WHEN ty.name IN ('nvarchar', 'nchar')
                           THEN '(' + IIF(c.max_length = -1, 'max', CAST(c.max_length / 2 AS varchar(11))) + ')'
                       WHEN ty.name IN ('varchar', 'char', 'varbinary', 'binary')
                           THEN '(' + IIF(c.max_length = -1, 'max', CAST(c.max_length AS varchar(11))) + ')'
                       WHEN ty.name IN ('decimal', 'numeric')
                           THEN '(' + CAST(c.precision AS varchar(11)) + ',' + CAST(c.scale AS varchar(11)) + ')'
                       WHEN ty.name IN ('datetime2', 'datetimeoffset', 'time') AND c.scale <> 7
                           THEN '(' + CAST(c.scale AS varchar(11)) + ')'
                       ELSE '' END,
                   c.is_nullable, c.collation_name
            FROM sys.columns c
            JOIN sys.tables t ON t.object_id = c.object_id
            JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            """,
    };

    private const string PostgreSql = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private const string SqlServer = "Microsoft.EntityFrameworkCore.SqlServer";
    private const string PomeloMySql = "Pomelo.EntityFrameworkCore.MySql";
    private const string MicrotingMySql = "Microting.EntityFrameworkCore.MySql";

    private const string MySqlCatalogue =
        """
        SELECT table_schema, TRUE, table_name, column_name, column_type, is_nullable = 'YES',
               collation_name
        FROM information_schema.columns
        WHERE table_schema = database()
        """;

    /// <summary>The other names PostgreSQL takes for a type, which it never gives back.</summary>
    private static readonly Dictionary<string, string> PostgreSqlAliases = new(StringComparer.Ordinal)
    {
        ["varchar"] = "character varying",
        ["char"] = "character",
        ["int"] = "integer",
        ["int2"] = "smallint",
        ["int4"] = "integer",
        ["int8"] = "bigint",
        ["bool"] = "boolean",
        ["decimal"] = "numeric",
        ["float4"] = "real",
        ["float8"] = "double precision",
        ["timestamp"] = "timestamp without time zone",
        ["timestamptz"] = "timestamp with time zone",
        ["time"] = "time without time zone",
        ["timetz"] = "time with time zone",
    };

    /// <inheritdoc />
    public string Provider => context.Database.ProviderName ?? "unknown";

    /// <inheritdoc />
    public DatabaseSnapshot Expect()
    {
        // Entity Framework leaves collations out of the model it runs queries on, and answers a question about one with
        // an exception.
        var model = context.GetService<IDesignTimeModel>().Model;

        return new DatabaseSnapshot(Provider, Mapped()
            .Select(table => new DatabaseCollection(table.Name, table.EntityType, table.Columns
                .Select(column => new DatabaseField(column.Name, Normalize(column.StoreType), column.IsNullable)
                {
                    Collation = NormalizeCollation(DeclaredCollation(model, column)),
                })
                .ToList()))
            .ToList());
    }

    /// <inheritdoc />
    public async Task<DatabaseSnapshot> ObserveAsync(CancellationToken cancellationToken = default)
    {
        if (!Catalogues.TryGetValue(Provider, out var sql))
        {
            throw new NotSupportedException(
                $"'{Provider}' does not read its own catalogue here, so there is nothing to compare the model " +
                "against — which is not the same as there being no drift. PostgreSQL, MySQL and SQL Server do.");
        }

        var (columns, isMariaDb) = await ReadAsync(sql, cancellationToken).ConfigureAwait(false);

        // Only the tables the model maps: a database is usually shared, and reporting every table an application
        // does not know about would bury the findings that matter.
        return new DatabaseSnapshot(Provider, Mapped()
            .Where(table => columns.ContainsKey(table.Name))
            .Select(table => new DatabaseCollection(table.Name, table.EntityType, columns[table.Name]
                .Select(field => isMariaDb && IsJson(field, table.Columns) ? field with { StoredType = "json" } : field)
                .ToList()))
            .ToList());
    }

    /// <summary>
    ///     Whether the model's <c>json</c> column is the one MariaDB made for it: there the type is another name for
    ///     <c>longtext</c> compared by its bytes, and that is how it gives it back. To MySQL they are two types.
    /// </summary>
    private bool IsJson(DatabaseField field, IEnumerable<IColumn> columns) =>
        field is { StoredType: "longtext", Collation: "utf8mb4_bin" }
        && columns.Any(column => column.Name == field.Name && Normalize(column.StoreType) == "json");

    /// <summary>
    ///     The collation the model declares for a column, or <c>null</c> when it leaves it to the database. The MySQL
    ///     providers also write on a column the one of its table or of the model, and one of their own on a
    ///     <see cref="Guid" />, which nobody declared.
    /// </summary>
    private string DeclaredCollation(IModel model, IColumn column)
    {
        // The database chooses how json is compared, so whatever the model says of it never reaches the column.
        if (Normalize(column.StoreType) == "json")
        {
            return null;
        }

        var table = model.GetRelationalModel().FindTable(column.Table.Name, column.Table.Schema);
        if (table?.FindColumn(column.Name) is not { } declared)
        {
            return null;
        }

        return declared.Collation
               ?? (declared[RelationalAnnotationNames.Collation] is string inherited
                   && (inherited == table[RelationalAnnotationNames.Collation] as string || inherited == model.GetCollation())
                   ? inherited
                   : null);
    }

    /// <summary>
    ///     The tables the model maps, as Entity Framework itself lays them out: a table holds the columns of every type
    ///     that shares it (a hierarchy, an owned type), and an owned type with a table of its own has one here.
    ///     One outside the connection's schema carries its schema in its name.
    /// </summary>
    private IEnumerable<(string Name, string EntityType, IEnumerable<IColumn> Columns)> Mapped() =>
        context.Model.GetRelationalModel().Tables.Select(table =>
        {
            var type = table.EntityTypeMappings.Select(mapping => mapping.TypeBase)
                .OrderBy(mapped => mapped is IEntityType entity && (entity.IsOwned() || entity.BaseType is not null))
                .First().ClrType;
            return (Qualified(table.Schema, table.Name), type.FullName ?? type.Name, table.Columns);
        });

    private static string Qualified(string? schema, string table) =>
        string.IsNullOrEmpty(schema) ? table : $"{schema}.{table}";

    /// <summary>
    ///     One spelling for a type. Case and the space after a facet's comma are flattened — <c>numeric(18, 2)</c> and
    ///     <c>numeric(18,2)</c> are the same type, while <c>timestamp with time zone</c> needs its spaces and must
    ///     survive — and so are the names and facets that mean the same type to the provider.
    /// </summary>
    private string Normalize(string? storedType)
    {
        var type = (storedType ?? string.Empty).Trim().ToLowerInvariant().Replace(", ", ",");
        switch (Provider)
        {
            case PostgreSql:
                var name = PostgreSqlName().Match(type).Value;
                return PostgreSqlAliases.TryGetValue(name, out var known) ? PostgreSqlType(known, type[name.Length..]) : type;
            case SqlServer:
                return type switch
                {
                    "timestamp" => "rowversion",
                    "datetime2(7)" or "datetimeoffset(7)" or "time(7)" => type[..^3],
                    _ => type,
                };
            default:
                // MariaDB still writes the display width of an integer, and MySQL no longer does. tinyint(1) is a bool.
                return type.StartsWith("tinyint(1)", StringComparison.Ordinal) ? type : IntegerWidth().Replace(type, "$1");
        }
    }

    /// <summary>One name for a collation, where the provider takes several, and none where the name is the database's own.</summary>
    private string NormalizeCollation(string collation) => (Provider, collation) switch
    {
        (_, null) => null,
        (SqlServer, _) => collation.Equals("DATABASE_DEFAULT", StringComparison.OrdinalIgnoreCase) ? null : collation,
        (PostgreSql, _) => collation,

        // utf8 is the old name of utf8mb3, and MariaDB puts the character set before the name of one that goes with any.
        _ => CharacterSet().Replace(collation.StartsWith("utf8_", StringComparison.OrdinalIgnoreCase)
            ? $"utf8mb3_{collation["utf8_".Length..]}"
            : collation, string.Empty),
    };

    /// <summary>
    ///     <c>timestamp(3)</c> puts its precision inside the full name, and an array keeps its brackets at the end:
    ///     <c>timestamp(3) without time zone[]</c>.
    /// </summary>
    private static string PostgreSqlType(string known, string facet)
    {
        var space = known.IndexOf(' ');
        var precision = facet.StartsWith('(') ? facet.IndexOf(')') + 1 : 0;
        return space > 0 && known.EndsWith("time zone", StringComparison.Ordinal)
            ? known[..space] + facet[..precision] + known[space..] + facet[precision..]
            : known + facet;
    }

    // The whole name only: "timestamp with time zone" is not an alias followed by something.
    [GeneratedRegex(@"^[a-z0-9]+(?=$|\(|\[)(?!.*\) with)", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PostgreSqlName();

    [GeneratedRegex(@"^(tinyint|smallint|mediumint|int|bigint)\(\d+\)", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex IntegerWidth();

    [GeneratedRegex("^[a-z0-9]+_(?=uca1400_)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex CharacterSet();

    private async Task<(Dictionary<string, List<DatabaseField>> Columns, bool IsMariaDb)> ReadAsync(string sql,
        CancellationToken cancellationToken)
    {
        var byTable = new Dictionary<string, List<DatabaseField>>(StringComparer.Ordinal);
        bool isMariaDb;

        // Through Entity Framework, which closes the connection only if this call opened it, and in whichever
        // transaction the context is in: SQL Server refuses a command that leaves it out.
        await context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var connection = context.Database.GetDbConnection();
            isMariaDb = Provider is PomeloMySql or MicrotingMySql
                        && connection.ServerVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase);

            await using var command = connection.CreateCommand();
            command.Transaction = context.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandText = sql;

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var (schema, table) = (reader.GetString(0), reader.GetString(2));
                var field = new DatabaseField(reader.GetString(3), Normalize(reader.GetString(4)), reader.GetBoolean(5))
                {
                    Collation = NormalizeCollation(reader.IsDBNull(6) ? null : reader.GetString(6)),
                };

                // The connection's own schema answers with its name and without: a model may write it out or not.
                Add(Qualified(schema, table), field);
                if (reader.GetBoolean(1))
                {
                    Add(table, field);
                }
            }
        }
        finally
        {
            await context.Database.CloseConnectionAsync().ConfigureAwait(false);
        }

        return (byTable, isMariaDb);

        void Add(string table, DatabaseField field)
        {
            if (!byTable.TryGetValue(table, out var fields))
            {
                byTable[table] = fields = [];
            }

            fields.Add(field);
        }
    }
}
