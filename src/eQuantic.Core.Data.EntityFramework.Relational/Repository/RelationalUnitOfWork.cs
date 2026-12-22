using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using eQuantic.Core.Data.EntityFramework.Relational.Sql;
using eQuantic.Core.Data.EntityFramework.Repository;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.EntityFramework.Relational.Repository;

/// <summary>
///     The shared non-generic relational unit of work. Providers derive their own thin
///     <c>UnitOfWork&lt;TDbContext&gt;</c> from <see cref="RelationalUnitOfWork{TDbContext}" />.
/// </summary>
public abstract class RelationalUnitOfWork : RelationalSqlExecutor
{
    // One lock per database: two contexts of one process must not migrate the same database at once, and the second
    // has to find it migrated when its call returns.
    private protected static readonly ConcurrentDictionary<string, object> Migrations = new();

    [Obsolete("No longer read. UpdateDatabase waits for a migration of the same database instead of skipping its own.")]
    protected static int IsMigrating;

    protected RelationalUnitOfWork(DbContext context) : base(context)
    {
    }

    internal DbContext GetDbContext() => Context;
}

public abstract class RelationalUnitOfWork<TDbContext> : RelationalUnitOfWork, ISqlUnitOfWork
    where TDbContext : DbContext
{
    private readonly TDbContext _context;
    private readonly IServiceProvider _serviceProvider;

    protected RelationalUnitOfWork(IServiceProvider serviceProvider, TDbContext context) : base(context)
    {
        _serviceProvider = serviceProvider;
        _context = context;
    }

    public int Commit()
    {
        return _context.SaveChanges();
    }

    public int CommitAndRefreshChanges()
    {
        while (true)
        {
            try
            {
                return _context.SaveChanges();
            }
            catch (DbUpdateConcurrencyException conflict)
            {
                if (!PendingChanges.TakeStoredValues(conflict))
                {
                    throw;
                }
            }
        }
    }

    public async Task<int> CommitAndRefreshChangesAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            try
            {
                return await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateConcurrencyException conflict)
            {
                if (!PendingChanges.TakeStoredValues(conflict))
                {
                    throw;
                }
            }
        }
    }

    public async Task<int> CommitAsync(CancellationToken cancellationToken = default)
    {
        return await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public int Commit(Action<SaveOptions> options)
    {
        return Commit();
    }

    public int CommitAndRefreshChanges(Action<SaveOptions> options)
    {
        return CommitAndRefreshChanges();
    }

    public Task<int> CommitAndRefreshChangesAsync(Action<SaveOptions> options, CancellationToken cancellationToken = default)
    {
        return CommitAndRefreshChangesAsync(cancellationToken);
    }

    public Task<int> CommitAsync(Action<SaveOptions> options, CancellationToken cancellationToken = default)
    {
        return CommitAsync(cancellationToken);
    }

    public Data.Repository.ISet<TEntity> CreateSet<TEntity>() where TEntity : class, IEntity =>
        InternalCreateSet<TEntity>();

    public void ApplyCurrentValues<TEntity>(TEntity original, TEntity current) where TEntity : class, IEntity
    {
        ((RelationalSet<TEntity>)InternalCreateSet<TEntity>()).ApplyCurrentValues(original, current);
    }

    public void Attach<TEntity>(TEntity item) where TEntity : class, IEntity
    {
        ((RelationalSet<TEntity>)InternalCreateSet<TEntity>()).Attach(item);
    }

    public IEnumerable<string> GetPendingMigrations()
    {
        return _context.Database.GetPendingMigrations();
    }

    public void LoadProperty<TEntity, TComplexProperty>(TEntity item, Expression<Func<TEntity, TComplexProperty>> selector)
        where TEntity : class, IEntity
        where TComplexProperty : class
    {
        ((RelationalSet<TEntity>)InternalCreateSet<TEntity>()).LoadProperty(item, selector);
    }

    public void LoadProperty<TEntity>(TEntity item, string propertyName)
        where TEntity : class, IEntity
    {
        ((RelationalSet<TEntity>)InternalCreateSet<TEntity>()).LoadProperty(item, propertyName);
    }

    public Task LoadPropertyAsync<TEntity, TComplexProperty>(TEntity item, Expression<Func<TEntity, TComplexProperty>> selector, CancellationToken cancellationToken = default)
        where TEntity : class, IEntity
        where TComplexProperty : class
    {
        return ((RelationalSet<TEntity>)InternalCreateSet<TEntity>()).LoadPropertyAsync(item, selector, cancellationToken);
    }

    public Task LoadPropertyAsync<TEntity>(TEntity item, string propertyName, CancellationToken cancellationToken = default)
        where TEntity : class, IEntity
    {
        return ((RelationalSet<TEntity>)InternalCreateSet<TEntity>()).LoadPropertyAsync(item, propertyName, cancellationToken);
    }

    public void LoadCollection<TEntity, TElement>(TEntity item,
        Expression<Func<TEntity, IEnumerable<TElement>>> navigationProperty,
        Expression<Func<TElement, bool>> filter = null) where TEntity : class where TElement : class
    {
        if (filter != null)
        {
            _context.Entry<TEntity>(item).Collection(navigationProperty).Query().Where(filter).Load();
        }
        else
        {
            _context.Entry<TEntity>(item).Collection(navigationProperty).Load();
        }
    }

    public async Task LoadCollectionAsync<TEntity, TElement>(TEntity item,
        Expression<Func<TEntity, IEnumerable<TElement>>> navigationProperty,
        Expression<Func<TElement, bool>> filter = null) where TEntity : class where TElement : class
    {
        if (filter != null)
        {
            await _context.Entry<TEntity>(item).Collection(navigationProperty).Query().Where(filter).LoadAsync().ConfigureAwait(false);
        }
        else
        {
            await _context.Entry<TEntity>(item).Collection(navigationProperty).LoadAsync().ConfigureAwait(false);
        }
    }

    public void Reload<TEntity>(TEntity item) where TEntity : class
    {
        var entry = _context.Entry(item);
        entry.CurrentValues.SetValues(entry.OriginalValues);
        entry.Reload();
    }

    public void RollbackChanges()
    {
        PendingChanges.Rollback(_context);
    }

    public void SetModified<TEntity>(TEntity item) where TEntity : class
    {
        //this operation also attach item in object state manager
        _context.Entry<TEntity>(item).State = EntityState.Modified;
    }

    public void UpdateDatabase()
    {
        var connection = _context.Database.GetDbConnection();
        lock (Migrations.GetOrAdd($"{connection.DataSource}/{connection.Database}", _ => new object()))
        {
            _context.Database.Migrate();
        }
    }

    public virtual SaveOptions GetSaveOptions()
    {
        return new SaveOptions();
    }

    public virtual IRepository<TEntity, TKey> GetRepository<TEntity, TKey>()
        where TEntity : class, IEntity<TKey>
    {
        return _serviceProvider.GetRequiredService<IRepository<TEntity, TKey>>();
    }

    public IAsyncRepository<TEntity, TKey> GetAsyncRepository<TEntity, TKey>()
        where TEntity : class, IEntity<TKey>
    {
        return _serviceProvider.GetRequiredService<IAsyncRepository<TEntity, TKey>>();
    }

    public IQueryableRepository<TEntity, TKey> GetQueryableRepository<TEntity, TKey>()
        where TEntity : class, IEntity<TKey>
    {
        return _serviceProvider.GetRequiredService<IQueryableRepository<TEntity, TKey>>();
    }

    public IAsyncQueryableRepository<TEntity, TKey> GetAsyncQueryableRepository<TEntity, TKey>()
        where TEntity : class, IEntity<TKey>
    {
        return _serviceProvider.GetRequiredService<IAsyncQueryableRepository<TEntity, TKey>>();
    }

    private Data.Repository.ISet<TEntity> InternalCreateSet<TEntity>() where TEntity : class, IEntity =>
        new RelationalSet<TEntity>(_context);
}
