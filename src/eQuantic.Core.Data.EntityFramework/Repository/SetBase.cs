using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using eQuantic.Core.Data.EntityFramework.Repository.Extensions;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace eQuantic.Core.Data.EntityFramework.Repository;

public abstract class SetBase<TEntity> : Data.Repository.ISet<TEntity> where TEntity : class, IEntity
{
    internal readonly DbContext DbContext;

    protected SetBase(DbContext context)
    {
        DbContext = context ?? throw new ArgumentNullException(nameof(context));
        InternalDbSet = context.Set<TEntity>();
    }

    public Type ElementType => ((IQueryable<TEntity>)InternalDbSet).ElementType;
    public Expression Expression => ((IQueryable<TEntity>)InternalDbSet).Expression;
    public LocalView<TEntity> Local => InternalDbSet.Local;
    public IQueryProvider Provider => ((IQueryable<TEntity>)InternalDbSet).Provider;
    internal DbSet<TEntity> InternalDbSet { get; private set; }

    public virtual void AddRange(IEnumerable<TEntity> entities)
    {
        InternalDbSet.AddRange(entities);
    }

    public virtual void AddRange(params TEntity[] entities)
    {
        InternalDbSet.AddRange(entities);
    }

    public virtual Task AddRangeAsync(IEnumerable<TEntity> entities, CancellationToken cancellationToken = default)
    {
        return InternalDbSet.AddRangeAsync(entities, cancellationToken);
    }

    public virtual Task AddRangeAsync(params TEntity[] entities)
    {
        return InternalDbSet.AddRangeAsync(entities);
    }

    public virtual void ApplyCurrentValues(TEntity original, TEntity current)
    {
        //if it is not attached, attach original and set current values
        DbContext.Entry<TEntity>(original).CurrentValues.SetValues(current);
    }

    /// <summary>
    ///     Starts tracking an entity as unchanged. One the context already tracks stays as it is: Entity Framework
    ///     would take it back to unchanged, and an insert or a change still to be saved would be lost.
    /// </summary>
    public virtual EntityEntry<TEntity> Attach(TEntity entity)
    {
        var entry = DbContext.Entry(entity);
        return entry.State == EntityState.Detached ? InternalDbSet.Attach(entity) : entry;
    }

    public virtual void AttachRange(IEnumerable<TEntity> entities)
    {
        foreach (var entity in entities)
        {
            Attach(entity);
        }
    }

    public virtual void AttachRange(params TEntity[] entities)
    {
        AttachRange((IEnumerable<TEntity>)entities);
    }

    public virtual void Delete(Expression<Func<TEntity, bool>> filter)
    {
        var entity = InternalDbSet.Single(filter);
        InternalDbSet.Remove(entity);
    }

    public abstract long DeleteMany(Expression<Func<TEntity, bool>> filter);

    public abstract Task<long> DeleteManyAsync(Expression<Func<TEntity, bool>> filter, CancellationToken cancellationToken = default);

    public override bool Equals(object obj)
    {
        return InternalDbSet.Equals(obj);
    }

    public virtual IEnumerable<TEntity> Execute()
    {
        return InternalDbSet.ToList();
    }

    public virtual TEntity Find<TKey>(TKey key)
    {
        return InternalDbSet.Find(DbContext.GetKeyValues<TEntity, TKey>(key));
    }

    public virtual async Task<TEntity> FindAsync(object[] keyValues, CancellationToken cancellationToken)
    {
        return await InternalDbSet.FindAsync(keyValues, cancellationToken).ConfigureAwait(false);
    }

    public virtual async Task<TEntity> FindAsync(params object[] keyValues)
    {
        return await InternalDbSet.FindAsync(keyValues).ConfigureAwait(false);
    }

    public virtual async Task<TEntity> FindAsync<TKey>(TKey key, CancellationToken cancellationToken = default)
    {
        return await InternalDbSet.FindAsync(DbContext.GetKeyValues<TEntity, TKey>(key), cancellationToken).ConfigureAwait(false);
    }

    public virtual IEnumerator<TEntity> GetEnumerator()
    {
        return ((IQueryable<TEntity>)InternalDbSet).GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return ((IQueryable<TEntity>)InternalDbSet).GetEnumerator();
    }

    public override int GetHashCode()
    {
        return InternalDbSet.GetHashCode();
    }

    public virtual void Insert(TEntity item)
    {
        InternalDbSet.Add(item);
    }

    public virtual async Task InsertAsync(TEntity item, CancellationToken cancellationToken = default)
    {
        await InternalDbSet.AddAsync(item, cancellationToken).ConfigureAwait(false);
    }

    public virtual EntityEntry<TEntity> Remove(TEntity entity)
    {
        return InternalDbSet.Remove(entity);
    }

    public virtual void RemoveRange(IEnumerable<TEntity> entities)
    {
        InternalDbSet.RemoveRange(entities);
    }

    public virtual void RemoveRange(params TEntity[] entities)
    {
        InternalDbSet.RemoveRange(entities);
    }

    public virtual void SetModified(TEntity item)
    {
        var entry = this.DbContext.Entry<TEntity>(item);

        if (DbContext.ChangeTracker.AutoDetectChangesEnabled && entry.State != EntityState.Detached)
        {
            return;
        }

        //this operation also attach item in object state manager
        entry.State = EntityState.Modified;
    }

    public override string ToString()
    {
        return InternalDbSet.ToString();
    }

    public virtual EntityEntry<TEntity> Update(TEntity entity)
    {
        return InternalDbSet.Update(entity);
    }

    public abstract long UpdateMany(Expression<Func<TEntity, bool>> filter, Expression<Func<TEntity, TEntity>> updateExpression);

    public abstract Task<long> UpdateManyAsync(Expression<Func<TEntity, bool>> filter,
        Expression<Func<TEntity, TEntity>> updateExpression, CancellationToken cancellationToken = default);

    public virtual void UpdateRange(IEnumerable<TEntity> entities)
    {
        InternalDbSet.UpdateRange(entities);
    }

    public virtual void UpdateRange(params TEntity[] entities)
    {
        InternalDbSet.UpdateRange(entities);
    }

    internal Expression<Func<TEntity, bool>> GetExpression<TKey>(TKey id)
    {
        return DbContext.GetFindByKeyExpression<TEntity, TKey>(id);
    }

    /// <summary>
    ///     Shapes a query from this set using the supplied <see cref="QueryOptions{TEntity}" />. The
    ///     translation (before-customization → specification/filter → the per-call
    ///     <paramref name="internalQueryAction" /> → includes → sortings → no-tracking → ignore
    ///     query-filters → tag → after-customization) lives in
    ///     <see cref="QueryableExtensions.ApplyOptions{TEntity}" /> so relational and document providers
    ///     share it. The query starts from the underlying <see cref="DbSet{TEntity}" /> (not the set
    ///     wrapper) so it is a real EF queryable and the async materialization operators work even when no
    ///     shaping is applied.
    /// </summary>
    /// <param name="options">The query options, or <c>null</c> for no shaping.</param>
    /// <param name="internalQueryAction">An optional per-call transformation (e.g. an explicit filter).</param>
    /// <param name="limit">
    ///     How many rows the read itself takes at most (one for a first, two for a single), or <c>null</c>. The caller
    ///     still limits the query it gets; only a locking read uses it, to lock no more rows than that.
    /// </param>
    /// <returns>The shaped query.</returns>
    internal IQueryable<TEntity> GetQueryable(QueryOptions<TEntity> options,
        Func<IQueryable<TEntity>, IQueryable<TEntity>> internalQueryAction = null, int? limit = null)
    {
        return options is { LocksRows: true }
            ? GetLockingQueryable(options, internalQueryAction, limit)
            : InternalDbSet.ApplyOptions(options, internalQueryAction, NullsPlacement);
    }

    /// <summary>
    ///     Shapes a query that locks the rows it returns (<see cref="QueryOptions{TEntity}.ForUpdate" />). A store with
    ///     no row locks refuses it, which is what happens here: a read that promised a lock must not quietly run
    ///     without one. The relational set overrides it.
    /// </summary>
    internal virtual IQueryable<TEntity> GetLockingQueryable(QueryOptions<TEntity> options,
        Func<IQueryable<TEntity>, IQueryable<TEntity>> internalQueryAction, int? limit)
    {
        throw new NotSupportedException(
            $"{DbContext.Database.ProviderName} has no row locks, so a read with ForUpdate cannot run here. Claim the " +
            "rows with a compare-and-set update instead (UpdateManyAsync with the state in its filter).");
    }

    /// <summary>
    ///     Shapes a query for a read that works over every matching row (a count, a sum, <c>All</c>) or that pages
    ///     by itself, refusing <c>Skip</c>/<c>Take</c> and <c>ForUpdate</c> first.
    /// </summary>
    /// <param name="options">The query options, or <c>null</c> for no shaping.</param>
    /// <param name="read">The read, as a refusal names it.</param>
    /// <returns>The shaped query.</returns>
    internal IQueryable<TEntity> GetQueryableOverEveryRow(QueryOptions<TEntity> options, string read)
    {
        QueryableExtensions.RefuseRowWindow(options, read);
        QueryableExtensions.RefuseRowLocks(options, read);
        return GetQueryable(options);
    }

    // How this context's store lets a sort place nulls, told by its provider (the document providers live in
    // their own packages, which this one does not reference).
    private protected NullsPlacement NullsPlacement => DbContext.Database.ProviderName switch
    {
        "Microsoft.EntityFrameworkCore.Cosmos" => NullsPlacement.SmallestByPathOnly,
        "MongoDB.EntityFrameworkCore" => NullsPlacement.Smallest,
        _ => NullsPlacement.AnyExpression,
    };
}
