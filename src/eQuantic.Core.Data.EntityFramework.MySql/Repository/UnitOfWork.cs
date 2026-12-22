using System;
using eQuantic.Core.Data.EntityFramework.Relational.Repository;
using eQuantic.Core.Data.EntityFramework.Relational.Sql;
using Microsoft.EntityFrameworkCore;

namespace eQuantic.Core.Data.EntityFramework.MySql.Repository;

/// <summary>
///     MySQL unit of work. The implementation lives in <see cref="RelationalUnitOfWork{TDbContext}" />;
///     MySQL uses the default ANSI <c>CALL</c> stored-procedure dialect, so no dialect override is
///     required. It has no functions that return rows.
/// </summary>
public abstract class UnitOfWork<TDbContext> : RelationalUnitOfWork<TDbContext>
    where TDbContext : DbContext
{
    protected UnitOfWork(IServiceProvider serviceProvider, TDbContext context) : base(serviceProvider, context)
    {
    }

    internal override string BuildFunctionSql(string name, SqlConfiguration config)
    {
        throw new NotSupportedException(
            $"MySQL has no functions that return rows, so ExecuteFunction cannot read an entity from '{name}'. Read a " +
            "single value with ExecuteRawSql, or the rows of a procedure with ExecuteRawSql and CALL.");
    }
}
