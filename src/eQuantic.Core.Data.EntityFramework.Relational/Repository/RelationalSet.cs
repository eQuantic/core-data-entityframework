using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using eQuantic.Core.Data.EntityFramework.Repository;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
#if NET6_0 || NETSTANDARD2_1
using Z.EntityFramework.Plus;
#endif

namespace eQuantic.Core.Data.EntityFramework.Relational.Repository;

/// <summary>
///     The shared relational entity set used by the SqlServer, PostgreSql and MySql providers.
/// </summary>
public class RelationalSet<TEntity> : SetBase<TEntity> where TEntity : class, IEntity
{
    public RelationalSet(DbContext context) : base(context)
    {
    }

    public override long DeleteMany(Expression<Func<TEntity, bool>> filter)
    {
#if NET6_0 || NETSTANDARD2_1
        return InternalDbSet.Where(filter).Delete();
#else
        return InternalDbSet.Where(filter).ExecuteDelete();
#endif
    }

    public override async Task<long> DeleteManyAsync(Expression<Func<TEntity, bool>> filter,
        CancellationToken cancellationToken = default)
    {
#if NET6_0 || NETSTANDARD2_1
        return await InternalDbSet.Where(filter).DeleteAsync(cancellationToken).ConfigureAwait(false);
#else
        return await InternalDbSet.Where(filter).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
#endif
    }

    public void LoadCollection<TChildEntity, TComplexProperty>(TChildEntity item,
        Expression<Func<TChildEntity, IEnumerable<TComplexProperty>>> selector)
        where TChildEntity : class
        where TComplexProperty : class
    {
        DbContext.Entry(item).Collection(selector).Load();
    }

    public void LoadCollection<TChildEntity>(TChildEntity item, string propertyName)
        where TChildEntity : class
    {
        DbContext.Entry(item).Collection(propertyName).Load();
    }

    public async Task LoadCollectionAsync<TChildEntity, TComplexProperty>(TChildEntity item,
        Expression<Func<TChildEntity, IEnumerable<TComplexProperty>>> selector)
        where TChildEntity : class where TComplexProperty : class
    {
        await DbContext.Entry(item).Collection(selector).LoadAsync().ConfigureAwait(false);
    }

    public async Task LoadCollectionAsync<TChildEntity>(TChildEntity item, string propertyName)
        where TChildEntity : class
    {
        await DbContext.Entry(item).Collection(propertyName).LoadAsync().ConfigureAwait(false);
    }

    /// <summary>
    ///     Loads the navigations at the given paths. A path goes on through every navigation it names, collections
    ///     included (<c>Steps.Logs</c> loads the logs of each step).
    /// </summary>
    public void LoadProperties(TEntity entity, params string[] properties)
    {
        foreach (var property in (properties ?? []).Where(property => !string.IsNullOrEmpty(property)))
        {
            LoadPath(entity, property.Split('.'));
        }
    }

    /// <inheritdoc cref="LoadProperties" />
    public async Task LoadPropertiesAsync(TEntity entity, params string[] properties)
    {
        foreach (var property in (properties ?? []).Where(property => !string.IsNullOrEmpty(property)))
        {
            await LoadPathAsync(entity, property.Split('.')).ConfigureAwait(false);
        }
    }

    public void LoadProperty<TChildEntity, TComplexProperty>(TChildEntity item,
        Expression<Func<TChildEntity, TComplexProperty>> selector)
        where TChildEntity : class
        where TComplexProperty : class
    {
        DbContext.Entry(item).Reference(selector).Load();
    }

    public void LoadProperty<TChildEntity>(TChildEntity item, string propertyName)
        where TChildEntity : class
    {
        DbContext.Entry(item).Navigation(propertyName).Load();
    }

    public async Task LoadPropertyAsync<TChildEntity, TComplexProperty>(TChildEntity item,
        Expression<Func<TChildEntity, TComplexProperty>> selector, CancellationToken cancellationToken = default)
        where TChildEntity : class where TComplexProperty : class
    {
        await DbContext.Entry(item).Reference(selector).LoadAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task LoadPropertyAsync<TChildEntity>(TChildEntity item, string propertyName,
        CancellationToken cancellationToken = default)
        where TChildEntity : class
    {
        await DbContext.Entry(item).Navigation(propertyName).LoadAsync(cancellationToken).ConfigureAwait(false);
    }

    public override long UpdateMany(Expression<Func<TEntity, bool>> filter,
        Expression<Func<TEntity, TEntity>> updateExpression)
    {
#if NET6_0 || NETSTANDARD2_1
        return InternalDbSet.Where(filter).Update(updateExpression);
#else
        var convertedExpression = ExpressionConverter<TEntity>.ConvertExpression(updateExpression);
        return InternalDbSet.Where(filter).ExecuteUpdate(convertedExpression);
#endif
    }

    public override async Task<long> UpdateManyAsync(Expression<Func<TEntity, bool>> filter,
        Expression<Func<TEntity, TEntity>> updateExpression, CancellationToken cancellationToken = default)
    {
#if NET6_0 || NETSTANDARD2_1
        return await InternalDbSet.Where(filter).UpdateAsync(updateExpression, cancellationToken).ConfigureAwait(false);
#else
        var convertedExpression = ExpressionConverter<TEntity>.ConvertExpression(updateExpression);
        return await InternalDbSet.Where(filter).ExecuteUpdateAsync(convertedExpression, cancellationToken).ConfigureAwait(false);
#endif
    }

    internal override IQueryable<TEntity> GetLockingQueryable(QueryOptions<TEntity> options,
        Func<IQueryable<TEntity>, IQueryable<TEntity>> internalQueryAction, int? limit)
    {
        return RowLocks.LockingQuery(DbContext, InternalDbSet, options, internalQueryAction, limit, NullsPlacement);
    }

    private void LoadPath(object item, string[] path, int index = 0)
    {
        var navigation = DbContext.Entry(item).Navigation(path[index]);
        if (!navigation.IsLoaded)
        {
            navigation.Load();
        }

        if (index + 1 < path.Length)
        {
            foreach (var next in Loaded(navigation))
            {
                LoadPath(next, path, index + 1);
            }
        }
    }

    private async Task LoadPathAsync(object item, string[] path, int index = 0)
    {
        var navigation = DbContext.Entry(item).Navigation(path[index]);
        if (!navigation.IsLoaded)
        {
            await navigation.LoadAsync().ConfigureAwait(false);
        }

        if (index + 1 < path.Length)
        {
            foreach (var next in Loaded(navigation))
            {
                await LoadPathAsync(next, path, index + 1).ConfigureAwait(false);
            }
        }
    }

    // A copy: loading the next step of the path can add to the collection while it is read.
    private static List<object> Loaded(NavigationEntry navigation)
    {
        return navigation.CurrentValue switch
        {
            null => [],
            IEnumerable collection when navigation is CollectionEntry => collection.Cast<object>().ToList(),
            var reference => [reference]
        };
    }
}
