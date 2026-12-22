using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using eQuantic.Core.Data.EntityFramework.Relational.Repository.Extensions;
using eQuantic.Core.Data.EntityFramework.Relational.Sql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace eQuantic.Core.Data.EntityFramework.Relational.Repository;

/// <summary>
///     The shared relational sql executor. Providers reuse this implementation and only override the
///     dialect-specific <see cref="BuildProcedureSql" /> when needed (e.g. SQL Server uses <c>EXEC</c>
///     whereas PostgreSQL/MySQL use the ANSI <c>CALL</c>).
/// </summary>
/// <seealso cref="ISqlExecutor" />
/// <seealso cref="IAsyncSqlExecutor" />
/// <seealso cref="IDisposable" />
public abstract class RelationalSqlExecutor : ISqlExecutor, IAsyncSqlExecutor, IDisposable
{
    /// <summary>
    ///     The context
    /// </summary>
    protected readonly DbContext Context;

    /// <summary>
    ///     The disposed
    /// </summary>
    protected bool Disposed;

    /// <summary>
    ///     The transaction
    /// </summary>
    protected IDbContextTransaction Transaction;

    /// <summary>
    ///     Initializes a new instance of the class
    /// </summary>
    /// <param name="context">The context</param>
    protected RelationalSqlExecutor(DbContext context)
    {
        Context = context;
    }

    /// <summary>
    ///     Begins the transaction using the specified cancellation token
    /// </summary>
    /// <param name="cancellationToken">The cancellation token</param>
    public async Task BeginTransactionAsync(CancellationToken cancellationToken = default)
    {
        EndTransaction();
        Transaction = await Context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Commits the transaction using the specified cancellation token
    /// </summary>
    /// <param name="cancellationToken">The cancellation token</param>
    public virtual async Task CommitTransactionAsync(CancellationToken cancellationToken = default)
    {
        if (Transaction != null)
        {
            await Transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            EndTransaction();
        }
    }

    /// <summary>
    ///     Rollbacks the transaction using the specified cancellation token
    /// </summary>
    /// <param name="cancellationToken">The cancellation token</param>
    public async Task RollbackTransactionAsync(CancellationToken cancellationToken = default)
    {
        if (Transaction != null)
        {
            await Transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            EndTransaction();
        }
    }

    /// <inheritdoc />
    public async Task<IEnumerable<T>> ExecuteRawSqlAsync<T>(string sql, Func<DbDataReader, T> map,
        Action<DefaultSqlConfiguration> config = null, CancellationToken cancellationToken = default)
    {
        return await RunAsync(sql, GetConfig(config), async command =>
        {
            await using var result = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            var items = new List<T>();
            while (await result.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                items.Add(map(result));
            }

            return items;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Executes the non query using the specified sql command
    /// </summary>
    /// <param name="sqlCommand">The sql command</param>
    /// <param name="config">The configuration.</param>
    /// <returns>The int</returns>
    public int ExecuteNonQuery(string sqlCommand,  Action<DefaultSqlConfiguration> config = null)
    {
        return Run(sqlCommand, GetConfig(config), command => command.ExecuteNonQuery());
    }

    /// <summary>
    /// Executes the function using the specified name
    /// </summary>
    /// <typeparam name="TResult">The result</typeparam>
    /// <param name="name">The name</param>
    /// <param name="config">The configuration.</param>
    /// <returns>The result</returns>
    public TResult ExecuteFunction<TResult>(string name, Action<DefaultSqlConfiguration> config = null) where TResult : class
    {
        var configuration = GetConfig(config);
        var sql = ParseFormat(BuildFunctionSql(name, configuration), configuration);
        return Context.Set<TResult>()
            .FromSqlRaw(sql, GetQueryParameters(configuration))
            .FirstOrDefault();
    }

    /// <summary>
    /// Executes the command using the specified command timeout
    /// </summary>
    /// <param name="sqlCommand">The sql command</param>
    /// <param name="config">The configuration.</param>
    /// <returns>The int</returns>
    public int ExecuteCommand(string sqlCommand, Action<DefaultSqlConfiguration> config = null)
    {
        return Run(sqlCommand, GetConfig(config), command =>
        {
            using var reader = command.ExecuteReader();
            object value = null;
            var returnsRows = reader.FieldCount > 0;
            if (returnsRows && reader.Read())
            {
                value = reader.GetValue(0);
            }

            // The count of affected rows is only complete once the reader is closed.
            reader.Close();
            return CommandResult(returnsRows, value, reader.RecordsAffected);
        });
    }

    /// <summary>
    ///     Executes the command using the specified command timeout
    /// </summary>
    /// <param name="sqlCommand">The sql command</param>
    /// <param name="config"></param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>A task containing the int</returns>
    public Task<int> ExecuteCommandAsync(string sqlCommand,
        Action<DefaultSqlConfiguration> config = null, CancellationToken cancellationToken = default)
    {
        return RunAsync(sqlCommand, GetConfig(config), async command =>
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            object value = null;
            var returnsRows = reader.FieldCount > 0;
            if (returnsRows && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                value = reader.GetValue(0);
            }

            // The count of affected rows is only complete once the reader is closed.
            await reader.CloseAsync().ConfigureAwait(false);
            return CommandResult(returnsRows, value, reader.RecordsAffected);
        }, cancellationToken);
    }

    /// <summary>
    ///     Executes the function using the specified name
    /// </summary>
    /// <typeparam name="TResult">The result</typeparam>
    /// <param name="name">The name</param>
    /// <param name="config"></param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>A task containing the result</returns>
    public Task<TResult> ExecuteFunctionAsync<TResult>(string name,
        Action<DefaultSqlConfiguration> config = null,
        CancellationToken cancellationToken = default) where TResult : class
    {
        var configuration = GetConfig(config);
        var sql = ParseFormat(BuildFunctionSql(name, configuration), configuration);
        return Context.Set<TResult>().FromSqlRaw(sql, GetQueryParameters(configuration))
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Executes the procedure using the specified name
    /// </summary>
    /// <param name="name">The name</param>
    /// <param name="config">The configuration</param>
    /// <returns>The int</returns>
    public int ExecuteProcedure(string name, Action<DefaultSqlConfiguration> config = null)
    {
        var configuration = GetConfig(config);
        return ExecuteCommand(BuildProcedureSql(name, configuration) + ";", config);
    }

    /// <summary>
    /// Executes the query using the specified sql query
    /// </summary>
    /// <typeparam name="TEntity">The entity</typeparam>
    /// <param name="sqlQuery">The sql query</param>
    /// <param name="config">The configuration.</param>
    /// <returns>An enumerable of t entity</returns>
    public IEnumerable<TEntity> ExecuteQuery<TEntity>(string sqlQuery, Action<DefaultSqlConfiguration> config = null) where TEntity : class
    {
        var configuration = GetConfig(config);
        var sql = ParseFormat(sqlQuery, configuration);
        return Context.Set<TEntity>().FromSqlRaw(sql, GetQueryParameters(configuration));
    }

    /// <summary>
    ///     Runs the operation in a transaction, which commits when it returns and rolls back when it throws. Within a
    ///     transaction already open it runs as part of it, and whoever began that one ends it. An operation that
    ///     begins or ends a transaction of its own is left to do so.
    /// </summary>
    /// <param name="operation">The operation</param>
    /// <exception cref="ArgumentNullException"></exception>
    public void ExecuteTransaction(Action<ISqlUnitOfWork> operation)
    {
        if (operation == null)
        {
            throw new ArgumentNullException(nameof(operation));
        }

        if (InTransaction)
        {
            operation.Invoke((ISqlUnitOfWork)this);
            return;
        }

        Context.Database.CreateExecutionStrategy().Execute(() =>
        {
            BeginTransaction();
            var transaction = Transaction;
            try
            {
                operation.Invoke((ISqlUnitOfWork)this);
                if (ReferenceEquals(Context.Database.CurrentTransaction, transaction))
                {
                    CommitTransaction();
                }
            }
            finally
            {
                EndTransaction();
            }
        });
    }

    /// <summary>
    ///     Executes the procedure using the specified name
    /// </summary>
    /// <param name="name">The name</param>
    /// <param name="config"></param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>A task containing the int</returns>
    public Task<int> ExecuteProcedureAsync(string name, Action<DefaultSqlConfiguration> config = null,
        CancellationToken cancellationToken = default)
    {
        var configuration = GetConfig(config);
        return ExecuteCommandAsync(BuildProcedureSql(name, configuration) + ";", config, cancellationToken);
    }

    /// <inheritdoc />
    public Task ExecuteTransactionAsync(Func<ISqlUnitOfWork, Task> operation,
        CancellationToken cancellationToken = default)
    {
        if (operation == null)
        {
            throw new ArgumentNullException(nameof(operation));
        }

        if (InTransaction)
        {
            return operation.Invoke((ISqlUnitOfWork)this);
        }

        return Context.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await BeginTransactionAsync(token).ConfigureAwait(false);
            var transaction = Transaction;
            try
            {
                await operation.Invoke((ISqlUnitOfWork)this).ConfigureAwait(false);
                if (ReferenceEquals(Context.Database.CurrentTransaction, transaction))
                {
                    await CommitTransactionAsync(token).ConfigureAwait(false);
                }
            }
            finally
            {
                EndTransaction();
            }
        }, cancellationToken);
    }

    /// <summary>
    ///     Begins the transaction
    /// </summary>
    public void BeginTransaction()
    {
        EndTransaction();
        Transaction = Context.Database.BeginTransaction();
    }

    /// <summary>
    ///     Commits the transaction
    /// </summary>
    public virtual void CommitTransaction()
    {
        Transaction?.Commit();
        EndTransaction();
    }

    /// <summary>
    /// Executes the raw sql using the specified sql
    /// </summary>
    /// <typeparam name="T">The </typeparam>
    /// <param name="sql">The sql</param>
    /// <param name="map">The map</param>
    /// <param name="config">The configuration.</param>
    /// <returns>The items</returns>
    public IEnumerable<T> ExecuteRawSql<T>(string sql, Func<DbDataReader, T> map,
        Action<DefaultSqlConfiguration> config = null)
    {
        return Run(sql, GetConfig(config), command =>
        {
            using var result = command.ExecuteReader();

            var items = new List<T>();
            while (result.Read())
            {
                items.Add(map(result));
            }

            return items;
        });
    }

    /// <summary>
    ///     Gets the open transaction, whoever began it, or <c>null</c>
    /// </summary>
    /// <returns>The db transaction</returns>
    public DbTransaction GetTransaction()
    {
        return Context.Database.CurrentTransaction?.GetDbTransaction();
    }

    /// <summary>
    ///     Rollbacks the transaction
    /// </summary>
    public void RollbackTransaction()
    {
        Transaction?.Rollback();
        EndTransaction();
    }

    /// <summary>
    ///     Joins a transaction somebody else began, who is also the one to commit it or roll it back
    /// </summary>
    /// <param name="transaction">The transaction</param>
    public void UseTransaction(DbTransaction transaction)
    {
        Context.Database.UseTransaction(transaction);
    }

    /// <summary>
    ///     Joins a transaction somebody else began, who is also the one to commit it or roll it back
    /// </summary>
    /// <param name="transaction">The transaction</param>
    /// <param name="cancellationToken">The cancellation token</param>
    public Task UseTransactionAsync(DbTransaction transaction, CancellationToken cancellationToken = default)
    {
        return Context.Database.UseTransactionAsync(transaction, cancellationToken);
    }

    /// <summary>
    ///     Builds the call of a function that returns rows, which is read as a table. Parameter values are emitted as
    ///     positional placeholders (<c>{0}</c>, <c>{1}</c>, …) so the values travel as
    ///     <see cref="System.Data.Common.DbParameter" />s through <c>FromSqlRaw</c> and are never
    ///     interpolated into the SQL text.
    /// </summary>
    /// <param name="name">The name</param>
    /// <param name="config">The configuration.</param>
    /// <returns>The string</returns>
    internal virtual string BuildFunctionSql(string name, SqlConfiguration config)
    {
        return $"SELECT * FROM {name}({GetPositionalPlaceholders(config.Parameters.Count)} )";
    }

    /// <summary>
    ///     Builds the stored-procedure invocation. The default is the ANSI <c>CALL name(args)</c> form;
    ///     SQL Server overrides this with <c>EXEC name args</c>. Parameter values are emitted as named
    ///     placeholders matching the <see cref="DbParameter" />s created by <see cref="SetCommand" />, so
    ///     the values are never interpolated into the SQL text.
    /// </summary>
    /// <param name="name">The procedure name.</param>
    /// <param name="config">The configuration.</param>
    /// <returns>The SQL text.</returns>
    internal virtual string BuildProcedureSql(string name, SqlConfiguration config)
    {
        return $"CALL {name}({GetNamedPlaceholders(config.Parameters.ToArray())} )";
    }

    /// <summary>
    ///     Builds a comma-separated list of positional placeholders (<c>{0}</c>, <c>{1}</c>, …) for the
    ///     given parameter count. Used by <c>FromSqlRaw</c>, which substitutes each placeholder with a
    ///     parameter reference.
    /// </summary>
    /// <param name="count">The number of parameters.</param>
    /// <returns>The placeholder string.</returns>
    internal static string GetPositionalPlaceholders(int count)
    {
        var cmdBuilder = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                cmdBuilder.Append(',');
            }

            cmdBuilder.Append(" {").Append(i).Append('}');
        }

        return cmdBuilder.ToString();
    }

    /// <summary>
    ///     Builds a comma-separated list of named placeholders (<c>@Param0</c>, <c>@Name</c>, …) using
    ///     the same naming convention as <see cref="SetCommand" />, so the placeholders bind to the
    ///     parameters added to the command.
    /// </summary>
    /// <param name="parameters">The parameters</param>
    /// <returns>The placeholder string.</returns>
    internal static string GetNamedPlaceholders(params ParamValue[] parameters)
    {
        var cmdBuilder = new StringBuilder();
        if (parameters is not { Length: > 0 })
        {
            return cmdBuilder.ToString();
        }

        for (var i = 0; i < parameters.Length; i++)
        {
            if (i > 0)
            {
                cmdBuilder.Append(',');
            }

            var parameterName = string.IsNullOrEmpty(parameters[i].Name) ? $"Param{i}" : parameters[i].Name;
            cmdBuilder.Append(" @").Append(parameterName);
        }

        return cmdBuilder.ToString();
    }

    /// <summary>
    ///     The parameters of a <c>FromSqlRaw</c> query, in the order of its positional placeholders. One with a name
    ///     also answers to it (<c>@name</c>), as it does in a command.
    /// </summary>
    /// <param name="config">The configuration.</param>
    /// <returns>The parameters, in the same order as the emitted placeholders.</returns>
    internal object[] GetQueryParameters(SqlConfiguration config)
    {
        if (config.Parameters.All(parameter => string.IsNullOrEmpty(parameter.Name)))
        {
            return config.Parameters.Select(parameter => parameter.Value).ToArray();
        }

        using var command = Context.Database.GetDbConnection().CreateCommand();
        return config.Parameters
            .Select(parameter => string.IsNullOrEmpty(parameter.Name)
                ? parameter.Value
                : NewParameter(command, parameter.Name, parameter.Value))
            .ToArray();
    }

    private bool InTransaction => Context.Database.CurrentTransaction != null
                                  || Context.Database.GetEnlistedTransaction() != null
                                  || System.Transactions.Transaction.Current != null;

    private void EndTransaction()
    {
        Transaction?.Dispose();
        Transaction = null;
    }

    /// <summary>
    ///     What a command answers: the first value of the rows it returns or, when it returns none, how many rows it
    ///     changed.
    /// </summary>
    private static int CommandResult(bool returnsRows, object value, int recordsAffected)
    {
        if (returnsRows)
        {
            return value is null or DBNull ? 0 : Convert.ToInt32(value);
        }

        // -1 is how a provider says that the statement changes no rows at all (a CREATE TABLE, a CALL).
        return Math.Max(recordsAffected, 0);
    }

    private static string ParseSql(string sql, SqlConfiguration config)
    {
        return !string.IsNullOrEmpty(config.Tag) ? GetQueryWithTag(sql, config.Tag) : sql;
    }

    // FromSqlRaw reads its text as a format, where a brace of the tag has to be written twice.
    private static string ParseFormat(string sql, SqlConfiguration config)
    {
        return !string.IsNullOrEmpty(config.Tag)
            ? GetQueryWithTag(sql, config.Tag.Replace("{", "{{").Replace("}", "}}"))
            : sql;
    }

    private T Run<T>(string sql, SqlConfiguration config, Func<DbCommand, T> run)
    {
        // Through Entity Framework, which closes the connection only if this call opened it.
        Context.Database.OpenConnection();
        try
        {
            using var command = NewCommand(sql, config);
            return run(command);
        }
        finally
        {
            Context.Database.CloseConnection();
        }
    }

    private async Task<T> RunAsync<T>(string sql, SqlConfiguration config, Func<DbCommand, Task<T>> run,
        CancellationToken cancellationToken)
    {
        await Context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = NewCommand(sql, config);
            return await run(command).ConfigureAwait(false);
        }
        finally
        {
            await Context.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    private DbCommand NewCommand(string sql, SqlConfiguration config)
    {
        var command = Context.Database.GetDbConnection().CreateCommand();

        // Whichever transaction the context is in, begun here or not: SQL Server refuses a command that leaves it out.
        command.Transaction = GetTransaction();
        command.CommandType = CommandType.Text;
        command.CommandTimeout = config.GetCommandTimeout(Context);

        var names = new List<string>();
        foreach (var parameter in config.Parameters)
        {
            var name = string.IsNullOrEmpty(parameter.Name) ? $"Param{names.Count}" : parameter.Name;
            names.Add(name);
            command.Parameters.Add(NewParameter(command, name, parameter.Value));
        }

        command.CommandText = ParseSql(NamePlaceholders(sql, names), config);
        return command;
    }

    private static DbParameter NewParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        return parameter;
    }

    /// <summary>
    ///     Turns the positional placeholders of a command (<c>{0}</c>) into the names of its parameters. One inside a
    ///     string literal is text, and stays.
    /// </summary>
    internal static string NamePlaceholders(string sql, IReadOnlyList<string> names)
    {
        return PlaceholderPattern.Replace(sql, match =>
            match.Groups[1].Success && int.TryParse(match.Groups[1].Value, out var index) && index < names.Count
                ? $"@{names[index]}"
                : match.Value);
    }

    private static readonly Regex PlaceholderPattern = new(@"'(?:[^']|'')*'|\{(\d+)\}",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>
    /// Gets the query with tag using the specified query
    /// </summary>
    /// <param name="query">The query</param>
    /// <param name="tag">The tag</param>
    /// <returns>The string</returns>
    internal static string GetQueryWithTag(string query, string tag)
    {
        // Every line of the tag is a comment of its own: from the second on, it would otherwise run as SQL.
        var queryBuilder = new StringBuilder();
        foreach (var line in tag.Split(LineBreaks, StringSplitOptions.None))
        {
            queryBuilder.AppendLine($"-- {line}");
        }

        queryBuilder.AppendLine();
        queryBuilder.Append(query);
        return queryBuilder.ToString();
    }

    // Every character some engine ends a line at.
    private static readonly string[] LineBreaks = ["\r\n", "\n", "\r", "\u0085", "\u2028", "\u2029"];

    private static DefaultSqlConfiguration GetConfig(Action<DefaultSqlConfiguration> config = null)
    {
        var configuration = new DefaultSqlConfiguration();
        config?.Invoke(configuration);

        return configuration;
    }

    /// <summary>
    ///     Disposes this instance
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    ///     Disposes the disposing
    /// </summary>
    /// <param name="disposing">The disposing</param>
    protected virtual void Dispose(bool disposing)
    {
        if (Disposed)
        {
            return;
        }

        if (disposing)
        {
            Transaction?.Dispose();
            Context?.Dispose();
        }

        Disposed = true;
    }
}
