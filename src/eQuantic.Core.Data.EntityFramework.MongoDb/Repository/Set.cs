using System.Linq.Expressions;
using eQuantic.Core.Data.EntityFramework.Repository;
using eQuantic.Core.Data.Repository;
using Microsoft.EntityFrameworkCore;

namespace eQuantic.Core.Data.EntityFramework.MongoDb.Repository;

/// <summary>
///     The MongoDB entity set. Its bulk operations go to the server as one command each, on the client and in the
///     transaction of the <see cref="DbContext" />; <see cref="EntityDocuments{TEntity}" /> says how they are translated.
/// </summary>
public class Set<TEntity> : SetBase<TEntity> where TEntity : class, IEntity
{
    private EntityDocuments<TEntity>? _documents;

    /// <summary>
    ///     Creates the set. The service provider is no longer read: the client is the context's own.
    /// </summary>
    public Set(IServiceProvider serviceProvider, DbContext context) : base(context)
    {
    }

    private EntityDocuments<TEntity> Documents => _documents ??= new EntityDocuments<TEntity>(DbContext);

    public override long DeleteMany(Expression<Func<TEntity, bool>> filter)
    {
        var documents = Documents.Filter(filter);
        return (Documents.Session is { } session
            ? Documents.Collection.DeleteMany(session, documents)
            : Documents.Collection.DeleteMany(documents)).DeletedCount;
    }

    public override async Task<long> DeleteManyAsync(Expression<Func<TEntity, bool>> filter, CancellationToken cancellationToken = default)
    {
        var documents = Documents.Filter(filter);
        return (await (Documents.Session is { } session
            ? Documents.Collection.DeleteManyAsync(session, documents, cancellationToken: cancellationToken)
            : Documents.Collection.DeleteManyAsync(documents, cancellationToken)).ConfigureAwait(false)).DeletedCount;
    }

    public override long UpdateMany(Expression<Func<TEntity, bool>> filter, Expression<Func<TEntity, TEntity>> updateExpression)
    {
        var documents = Documents.Filter(filter);
        var update = Documents.Update(updateExpression);
        return (Documents.Session is { } session
            ? Documents.Collection.UpdateMany(session, documents, update)
            : Documents.Collection.UpdateMany(documents, update)).ModifiedCount;
    }

    public override async Task<long> UpdateManyAsync(Expression<Func<TEntity, bool>> filter, Expression<Func<TEntity, TEntity>> updateExpression, CancellationToken cancellationToken = default)
    {
        var documents = Documents.Filter(filter);
        var update = Documents.Update(updateExpression);
        return (await (Documents.Session is { } session
            ? Documents.Collection.UpdateManyAsync(session, documents, update, cancellationToken: cancellationToken)
            : Documents.Collection.UpdateManyAsync(documents, update, cancellationToken: cancellationToken)).ConfigureAwait(false)).ModifiedCount;
    }
}
