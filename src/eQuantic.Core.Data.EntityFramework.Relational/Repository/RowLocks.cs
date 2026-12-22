using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Linq.Expressions;
using System.Text;
using System.Text.RegularExpressions;
using System.Transactions;
using eQuantic.Core.Data.EntityFramework.Repository.Extensions;
using eQuantic.Core.Data.Repository.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace eQuantic.Core.Data.EntityFramework.Relational.Repository;

/// <summary>
///     The reads that lock the rows they return (<see cref="QueryOptions{TEntity}.ForUpdate" />), which Entity
///     Framework Core has no operator for.
///     <para>
///         SQL Server locks by table hint, so the read starts from the entity's table with the hint on it and everything
///         else composes over that. PostgreSQL, MySQL and MariaDB lock by a clause that ends the statement choosing the
///         rows, so that statement (the filter, the order and the window, as Entity Framework translates them) becomes the
///         source of the read, with the clause at its end, and the includes and the map compose over the rows it locked.
///     </para>
///     <para>
///         Whatever cannot be locked this way is refused. None of these reads may run without its lock.
///     </para>
/// </summary>
internal static class RowLocks
{
    private const string SqlServer = "Microsoft.EntityFrameworkCore.SqlServer";
    private const string PostgreSql = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private const string PomeloMySql = "Pomelo.EntityFrameworkCore.MySql";
    private const string MicrotingMySql = "Microting.EntityFrameworkCore.MySql";

    /// <summary>Shapes the query of a locking read.</summary>
    /// <param name="context">The context the read runs on.</param>
    /// <param name="set">The entity's set.</param>
    /// <param name="options">The read's options.</param>
    /// <param name="criteria">The read's own filter, or <c>null</c>.</param>
    /// <param name="limit">How many rows the read takes at most, whatever its options say, or <c>null</c>.</param>
    /// <param name="placement">How the store can place nulls in an order.</param>
    internal static IQueryable<TEntity> LockingQuery<TEntity>(DbContext context, DbSet<TEntity> set,
        QueryOptions<TEntity> options, Func<IQueryable<TEntity>, IQueryable<TEntity>> criteria, int? limit,
        NullsPlacement placement)
        where TEntity : class
    {
        var provider = context.Database.ProviderName;
        if (provider is not (SqlServer or PostgreSql or PomeloMySql or MicrotingMySql))
        {
            throw new NotSupportedException(
                $"A read with ForUpdate locks rows on SQL Server, PostgreSQL, MySQL and MariaDB, and {provider} is none " +
                "of them: it would run without its lock.");
        }

        if (context.Database.CurrentTransaction is null && context.Database.GetEnlistedTransaction() is null
                                                        && Transaction.Current is null)
        {
            throw new InvalidOperationException(
                "A read with ForUpdate locks its rows until the transaction ends: begin one with BeginTransactionAsync first.");
        }

        var table = LockableTable(set.EntityType);
        var sql = context.GetService<ISqlGenerationHelper>();

        // One statement, whatever the context's default is: a split query would choose its rows again for each
        // include, and could choose others.
        return (provider == SqlServer
                ? FromHintedTable(set, table, sql, options.SkipsLockedRows)
                    .ApplyOptions(options, criteria, placement)
                : FromLockedRows(context, set, table, sql, options, criteria, limit, placement))
            .AsSingleQuery();
    }

    // ---------------------------------------------------------------- SQL Server: a table hint

    /// <summary>
    ///     The entity's table, hinted: <c>UPDLOCK</c> holds the rows for the transaction, <c>ROWLOCK</c> keeps the lock
    ///     to the rows, and <c>READPAST</c> leaves out the rows another transaction holds.
    /// </summary>
    private static IQueryable<TEntity> FromHintedTable<TEntity>(DbSet<TEntity> set, ITable table,
        ISqlGenerationHelper sql, bool skipLocked)
        where TEntity : class
    {
        // Every column by name: SELECT * leaves out the hidden ones (a temporal table's period).
        var columns = string.Join(", ", table.Columns.Select(column => sql.DelimitIdentifier(column.Name)));
        var hint = skipLocked ? "UPDLOCK, ROWLOCK, READPAST" : "UPDLOCK, ROWLOCK";

        return set.FromSqlRaw(EscapeBraces(
            $"SELECT {columns} FROM {sql.DelimitIdentifier(table.Name, table.Schema)} WITH ({hint})"));
    }

    // ---------------------------------------------------------------- PostgreSQL, MySQL, MariaDB: a clause

    private static IQueryable<TEntity> FromLockedRows<TEntity>(DbContext context, DbSet<TEntity> set, ITable table,
        ISqlGenerationHelper sql, QueryOptions<TEntity> options,
        Func<IQueryable<TEntity>, IQueryable<TEntity>> criteria, int? limit, NullsPlacement placement)
        where TEntity : class
    {
        var rows = RowsToLock(set, options, criteria, limit, placement);
        var (statement, parameters) = LockingStatement(context, table, sql, rows, options.SkipsLockedRows);

        // The rows are chosen. What is left is what the read does with them: the order again, since neither a join over a
        // subquery nor a row that changed while the lock was awaited keeps the statement's own, and the customizations
        // again for what they say about loading (an include, no tracking) rather than about choosing.
        var query = set.FromSqlRaw(statement, parameters)
            .ApplyBefore(options)
            .ApplyIncludes(options, placement)
            .ApplySorts(options.Sortings, options.NullsOrderOf, placement)
            .ApplyModes(options);

        return options.AfterCustomization is { } after ? after(query) : query;
    }

    private static IQueryable<TEntity> ApplyBefore<TEntity>(this IQueryable<TEntity> query, QueryOptions<TEntity> options)
        where TEntity : class
    {
        return options.BeforeCustomization is { } before ? before(query) : query;
    }

    /// <summary>The rows the read returns, and no others: the lock goes on all of them.</summary>
    private static IQueryable<TEntity> RowsToLock<TEntity>(DbSet<TEntity> set, QueryOptions<TEntity> options,
        Func<IQueryable<TEntity>, IQueryable<TEntity>> criteria, int? limit, NullsPlacement placement)
        where TEntity : class
    {
        var rows = set.ApplyCriteria(options, criteria)
            .ApplySorts(options.Sortings, options.NullsOrderOf, placement);

        var skips = options.SkipCount is > 0 ? 1 : 0;
        if (skips > 0)
        {
            rows = rows.Skip(options.SkipCount.Value);
        }

        // The read's own limit applies after the after-customization, which may still filter; without one, the two
        // limits are one.
        var after = options.AfterCustomization;
        var take = after is null && limit is not null
            ? Math.Min(options.TakeCount ?? limit.Value, limit.Value)
            : options.TakeCount;
        if (take is not null)
        {
            rows = rows.Take(take.Value);
        }

        if (options.IgnoreQueryFilters)
        {
            rows = rows.IgnoreQueryFilters();
        }

        if (after is not null)
        {
            rows = after(rows);
            rows = limit is null ? rows : rows.Take(limit.Value);
        }

        // The customizations run again over the locked rows. A filter, an order or a limit gives the same rows twice; a
        // skip would skip twice.
        if (Skips(rows.Expression) > skips)
        {
            throw Refusal("a customization skips rows, which it would do again over the rows it locked; use " +
                          "QueryOptions.Skip");
        }

        return rows;
    }

    private static int Skips(Expression expression)
    {
        var skips = 0;
        while (expression is MethodCallExpression { Object: null, Arguments: { Count: > 0 } arguments } call)
        {
            skips += call.Method.DeclaringType == typeof(Queryable) && call.Method.Name == nameof(Queryable.Skip) ? 1 : 0;
            expression = arguments[0];
        }

        return skips;
    }

    /// <summary>
    ///     The statement that chooses the rows, reading the entity's columns and ending with the lock:
    ///     <c>SELECT j.… FROM jobs AS j WHERE … ORDER BY … LIMIT … FOR UPDATE OF j SKIP LOCKED</c>.
    /// </summary>
    private static (string Statement, object[] Parameters) LockingStatement<TEntity>(DbContext context, ITable table,
        ISqlGenerationHelper sql, IQueryable<TEntity> rows, bool skipLocked)
        where TEntity : class
    {
        // Asked for a key column alone, Entity Framework writes the choice of the rows and nothing else: no include, no
        // join to an owned collection.
        var key = context.Model.FindEntityType(typeof(TEntity))!.FindPrimaryKey()!.Properties[0];
        var keyColumn = key.GetColumnName(StoreObjectIdentifier.Table(table.Name, table.Schema));

        string text;
        DbParameter[] parameters;
        using (var command = SelectKey(rows, key).CreateDbCommand())
        {
            text = command.CommandText;
            parameters = command.Parameters.Cast<DbParameter>().ToArray();
            command.Parameters.Clear();
        }

        // Read straight from the entity's own table, once: a row that comes through a subquery, a DISTINCT or a view is
        // not one this statement can lock.
        var head = Regex.Match(text,
            @"\A(?<comments>(?:--[^\n]*\n|\s)*)SELECT (?<alias>[^\s.]+)\." + Regex.Escape(sql.DelimitIdentifier(keyColumn!)) +
            @"\s+(?<source>FROM " + Regex.Escape(sql.DelimitIdentifier(table.Name, table.Schema)) + @" AS \k<alias>(?=\s|\z))",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        if (!head.Success)
        {
            throw Refusal("its rows do not come straight from the entity's table (a customization limits them before " +
                          "another step, makes them distinct, or combines two queries)");
        }

        var alias = head.Groups["alias"].Value;
        var isMySql = context.Database.ProviderName is PomeloMySql or MicrotingMySql;
        var body = text[head.Groups["source"].Index..];

        var statement = new StringBuilder(head.Groups["comments"].Value)
            .Append("SELECT ")
            .AppendJoin(", ", table.Columns.Select(column => $"{alias}.{sql.DelimitIdentifier(column.Name)}"))
            .Append('\n')
            .Append(RenameParameters(body, parameters, isMySql))
            .Append("\nFOR UPDATE");

        // Only the entity's rows, not those a filter or an order joined. MariaDB has no OF, and locks them all.
        if (!isMySql || !IsMariaDb(context))
        {
            statement.Append(" OF ").Append(alias);
        }

        if (skipLocked)
        {
            statement.Append(" SKIP LOCKED");
        }

        return (EscapeBraces(statement.ToString()), parameters.Cast<object>().ToArray());
    }

    private static IQueryable SelectKey<TEntity>(IQueryable<TEntity> rows, IProperty key)
    {
        var row = Expression.Parameter(typeof(TEntity), "row");
        var value = Expression.Call(typeof(EF), nameof(EF.Property), [key.ClrType], row, Expression.Constant(key.Name));
        return rows.Provider.CreateQuery(Expression.Call(typeof(Queryable), nameof(Queryable.Select),
            [typeof(TEntity), key.ClrType], rows.Expression, Expression.Quote(Expression.Lambda(value, row))));
    }

    /// <summary>
    ///     Gives the statement's parameters names of their own. It becomes part of another query, whose parameters Entity
    ///     Framework names the same way (after the variable they came from), and two parameters of one name would be read as
    ///     one.
    /// </summary>
    private static string RenameParameters(string statement, IReadOnlyList<DbParameter> parameters, bool backslashEscapes)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < parameters.Count; i++)
        {
            var name = $"eq_lock_{i}";
            names.Add(parameters[i].ParameterName.TrimStart('@'), name);
            parameters[i].ParameterName = name;
        }

        var renamed = new StringBuilder(statement.Length);
        for (var i = 0; i < statement.Length;)
        {
            var end = i + 1;
            if (statement[i] is '\'' or '"' or '`')
            {
                // A literal or a quoted name is copied as it is; a doubled quote reads as two of them side by side.
                var escapes = statement[i] == '\'' && (backslashEscapes || (i > 0 && statement[i - 1] is 'E' or 'e'));
                while (end < statement.Length && statement[end] != statement[i])
                {
                    end += escapes && statement[end] == '\\' ? 2 : 1;
                }

                end = Math.Min(end + 1, statement.Length);
            }
            else if (statement[i] == '@')
            {
                while (end < statement.Length && (char.IsLetterOrDigit(statement[end]) || statement[end] == '_'))
                {
                    end++;
                }

                if (names.TryGetValue(statement[(i + 1)..end], out var name))
                {
                    renamed.Append('@').Append(name);
                    i = end;
                    continue;
                }
            }

            renamed.Append(statement, i, end - i);
            i = end;
        }

        return renamed.ToString();
    }

    private static bool IsMariaDb(DbContext context)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State == ConnectionState.Open)
        {
            return IsMariaDb(connection);
        }

        // Inside an ambient transaction the connection opens with the first command, which this read may be.
        context.Database.OpenConnection();
        try
        {
            return IsMariaDb(connection);
        }
        finally
        {
            context.Database.CloseConnection();
        }
    }

    private static bool IsMariaDb(DbConnection connection)
    {
        return connection.ServerVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- what can be locked

    /// <summary>
    ///     The one table that holds the entity's rows. An entity spread over several (table per type or per concrete type,
    ///     entity splitting), read from a view or a query, or without a key has no single row to lock.
    /// </summary>
    private static ITable LockableTable(IEntityType entityType)
    {
        var tables = entityType.GetDerivedTypesInclusive()
            .SelectMany(type => type.GetTableMappings())
            .Select(mapping => mapping.Table)
            .Distinct()
            .ToList();

        if (tables.Count != 1 || entityType.FindPrimaryKey() is null || entityType.GetViewMappings().Any()
            || entityType.GetSqlQueryMappings().Any() || entityType.GetFunctionMappings().Any())
        {
            throw Refusal($"'{entityType.DisplayName()}' is not read, by key, from a single table");
        }

        return tables[0];
    }

    private static NotSupportedException Refusal(string reason)
    {
        return new NotSupportedException($"This read cannot lock its rows with ForUpdate: {reason}.");
    }

    /// <summary><c>FromSqlRaw</c> reads its text as a format string.</summary>
    private static string EscapeBraces(string sql)
    {
        return sql.Replace("{", "{{").Replace("}", "}}");
    }
}
