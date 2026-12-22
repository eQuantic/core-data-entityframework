using System.Linq.Expressions;
using System.Reflection;
using eQuantic.Core.Data.EntityFramework.Repository;
using eQuantic.Core.Data.Repository;
using Microsoft.EntityFrameworkCore;

namespace eQuantic.Core.Data.EntityFramework.CosmosDb.Repository;

/// <summary>
///     The Azure Cosmos DB entity set. Cosmos has no server-side set-based delete/update
///     (<c>ExecuteDelete</c>/<c>ExecuteUpdate</c> are relational-only), so the bulk operations load the
///     matching entities through the <see cref="DbContext" /> and delete/modify them via the change
///     tracker before saving. Changes of the context that are not saved yet stay out of it, as they do when a store has
///     the operation: they are written by the commit, not by a bulk operation that runs before it. Every other set behaviour is inherited from <see cref="SetBase{TEntity}" />.
/// </summary>
public class Set<TEntity> : SetBase<TEntity> where TEntity : class, IEntity
{
    public Set(DbContext context) : base(context)
    {
    }

    public override long DeleteMany(Expression<Func<TEntity, bool>> filter)
    {
        return Run(filter, items => InternalDbSet.RemoveRange(items));
    }

    public override Task<long> DeleteManyAsync(Expression<Func<TEntity, bool>> filter, CancellationToken cancellationToken = default)
    {
        return RunAsync(filter, items => InternalDbSet.RemoveRange(items), cancellationToken);
    }

    public override long UpdateMany(Expression<Func<TEntity, bool>> filter, Expression<Func<TEntity, TEntity>> updateExpression)
    {
        var setters = CosmosUpdateExpression.ExtractSetters(updateExpression);
        return Run(filter, items => Apply(items, setters));
    }

    public override Task<long> UpdateManyAsync(Expression<Func<TEntity, bool>> filter, Expression<Func<TEntity, TEntity>> updateExpression, CancellationToken cancellationToken = default)
    {
        var setters = CosmosUpdateExpression.ExtractSetters(updateExpression);
        return RunAsync(filter, items => Apply(items, setters), cancellationToken);
    }

    private long Run(Expression<Func<TEntity, bool>> filter, Action<IReadOnlyList<TEntity>> change)
    {
        var restore = PendingChanges.SetAside(DbContext);
        try
        {
            var items = InternalDbSet.Where(filter).ToList();
            if (items.Count > 0)
            {
                change(items);
                DbContext.SaveChanges();
            }

            return items.Count;
        }
        finally
        {
            restore();
        }
    }

    private async Task<long> RunAsync(Expression<Func<TEntity, bool>> filter, Action<IReadOnlyList<TEntity>> change,
        CancellationToken cancellationToken)
    {
        var restore = PendingChanges.SetAside(DbContext);
        try
        {
            var items = await InternalDbSet.Where(filter).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (items.Count > 0)
            {
                change(items);
                await DbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            return items.Count;
        }
        finally
        {
            restore();
        }
    }

    private static void Apply(IReadOnlyList<TEntity> items,
        IReadOnlyList<(PropertyInfo Property, Func<TEntity, object?> Value)> setters)
    {
        foreach (var item in items)
        {
            foreach (var (property, value) in setters)
            {
                property.SetValue(item, value(item));
            }
        }
    }
}
