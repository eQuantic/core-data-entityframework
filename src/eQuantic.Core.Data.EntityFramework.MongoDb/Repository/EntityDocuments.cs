using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Transactions;
using eQuantic.Core.Data.EntityFramework.Repository;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using MongoDB.Driver.Linq;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Serializers;
using MongoDB.EntityFrameworkCore.Storage;
using ExpressionVisitor = System.Linq.Expressions.ExpressionVisitor;

namespace eQuantic.Core.Data.EntityFramework.MongoDb.Repository;

/// <summary>
///     The documents of an entity as Entity Framework maps them, for the bulk operations the driver runs by itself.
///     <para>
///         The driver has a mapping of its own, which knows nothing of the model: it would look for a renamed property
///         under its CLR name, match nothing and report success. So filters and updates are translated with the
///         serializer Entity Framework reads and writes the entity with, in the transaction of the context, and keep to
///         what a query of the entity can see: its type in a hierarchy and the model's global filters.
///     </para>
///     <para>
///         The provider's own <c>ExecuteDelete</c> and <c>ExecuteUpdate</c> do not replace this: they exist for EF Core
///         10 alone, and the two package lines must change the same documents.
///     </para>
/// </summary>
internal sealed class EntityDocuments<TEntity> where TEntity : class
{
    private readonly DbContext _context;
    private readonly IEntityType _entityType;
    private readonly BsonSerializerFactory _serializers = new();
    private readonly RenderArgs<TEntity> _mapping;

    public EntityDocuments(DbContext context)
    {
        _context = context;
        _entityType = context.Model.FindEntityType(typeof(TEntity)) ?? throw new InvalidOperationException(
            $"'{typeof(TEntity).Name}' is not part of the model of '{context.GetType().Name}'.");
        _mapping = new RenderArgs<TEntity>((IBsonSerializer<TEntity>)ProviderInternals.GetEntitySerializer(_serializers, _entityType),
            BsonSerializer.SerializerRegistry);
        Collection = context.GetService<IMongoClientWrapper>().Database
            .GetCollection<BsonDocument>(_entityType.GetCollectionName());
    }

    public IMongoCollection<BsonDocument> Collection { get; }

    /// <summary>The session of the transaction the context is in, or <c>null</c>.</summary>
    public IClientSessionHandle? Session =>
        _context.Database.CurrentTransaction is MongoTransaction transaction ? ProviderInternals.GetSession(transaction) : null;

    /// <summary>
    ///     The documents an operation reaches. What the provider refuses in a query, because the server would do something
    ///     else, is refused here too.
    /// </summary>
    public FilterDefinition<BsonDocument> Filter(Expression<Func<TEntity, bool>> filter)
    {
        if (Transaction.Current is not null)
        {
            throw new NotSupportedException(
                "MongoDB takes no part in an ambient transaction: disposing the scope would undo nothing. Use " +
                "Database.BeginTransaction.");
        }

        new OrderGuard(_context.Model).Visit(filter);
        var filters = GlobalFilters().Append(filter)
            .Select(expression => (FilterDefinition<BsonDocument>)
                new ExpressionFilterDefinition<TEntity>(expression).Render(_mapping));

        return Builders<BsonDocument>.Filter.And(OfType().Concat(filters));
    }

    /// <summary>
    ///     The update as a pipeline of one <c>$set</c>, so that a value may read the document it changes
    ///     (<c>x =&gt; new Job { Attempts = x.Attempts + 1 }</c>) and the document is still changed at once.
    /// </summary>
    public UpdateDefinition<BsonDocument> Update(Expression<Func<TEntity, TEntity>> update)
    {
        ArgumentNullException.ThrowIfNull(update);

        if (update.Body is not MemberInitExpression { Bindings.Count: > 0 } initialization)
        {
            throw new NotSupportedException(
                "UpdateMany takes the properties to set as a member initialization, e.g. " +
                "x => new Entity { Status = \"Paid\", Total = x.Total + 1 }.");
        }

        var values = new BsonDocument();
        var computed = new List<MemberBinding>();
        foreach (var binding in initialization.Bindings)
        {
            if (binding is not MemberAssignment { Member: PropertyInfo } assignment)
            {
                throw new NotSupportedException(
                    $"UpdateMany cannot set '{binding.Member.Name}' that way: only the assignment of a property is supported.");
            }

            var readsTheDocument = ParameterReader.Reads(assignment.Expression, update.Parameters[0]);
            if (_entityType.FindNavigation(binding.Member.Name) is { } navigation)
            {
                if (readsTheDocument)
                {
                    throw new NotSupportedException(
                        $"UpdateMany cannot set '{navigation.Name}' from the document it updates: the values of an " +
                        "owned entity are computed before the update is sent.");
                }

                var source = Chosen(assignment.Expression);
                Set(values, navigation, source, Evaluate(source), "");
            }
            else if (_entityType.FindProperty(binding.Member.Name) is { } property)
            {
                if (readsTheDocument)
                {
                    computed.Add(binding);
                }
                else
                {
                    Set(values, Field((IBsonDocumentSerializer)_mapping.DocumentSerializer, property.Name),
                        Evaluate(assignment.Expression), "");
                }
            }
            else
            {
                throw new NotSupportedException(
                    $"UpdateMany cannot set '{binding.Member.Name}': the model does not map it to the documents of " +
                    $"'{typeof(TEntity).Name}'.");
            }
        }

        if (computed.Count > 0)
        {
            var set = PipelineStageDefinitionBuilder.Set(Expression.Lambda<Func<TEntity, TEntity>>(
                initialization.Update(initialization.NewExpression, computed), update.Parameters));
            values.Merge(set.Render(_mapping).Document["$set"].AsBsonDocument);
        }

        if (values.ElementCount == 0)
        {
            throw new NotSupportedException("UpdateMany was given an owned entity without values, which sets nothing.");
        }

        return Builders<BsonDocument>.Update.Pipeline(new[] { new BsonDocument("$set", values) });
    }

    /// <summary>
    ///     Sets the values of an owned entity one by one, and leaves alone the ones it does not give. Made in the update
    ///     (<c>new Address { City = "Porto" }</c>), it gives what is written there. Made elsewhere, it gives all it holds.
    /// </summary>
    private void Set(BsonDocument values, IReadOnlyNavigation navigation, Expression? source, object? owned, string prefix)
    {
        var owner = navigation.TargetEntityType;
        if (!owner.IsOwned() || navigation.IsCollection)
        {
            throw new NotSupportedException(
                $"UpdateMany cannot set '{navigation.Name}': of the entities a document holds, only a single owned one can be set.");
        }

        var path = $"{prefix}{owner.GetContainingElementName()}";
        if (owned is null)
        {
            values[path] = BsonNull.Value;
            return;
        }

        var given = Given(navigation, source);
        var serializer = (IBsonDocumentSerializer)ProviderInternals.GetEntitySerializer(_serializers, owner);
        foreach (var property in owner.GetProperties().Where(property => property.PropertyInfo is not null))
        {
            if (given?.ContainsKey(property.Name) != false && property.PropertyInfo!.GetValue(owned) is { } value)
            {
                Set(values, Field(serializer, property.Name), value, $"{path}.");
            }
        }

        foreach (var child in owner.GetNavigations().Where(child => !child.IsOnDependent && child.PropertyInfo is not null
                     && given?.ContainsKey(child.Name) != false))
        {
            var value = child.PropertyInfo!.GetValue(owned);
            if (value is not null && !(child.IsCollection && value is IEnumerable items && !items.Cast<object>().Any()))
            {
                Set(values, child, given is null ? null : Chosen(given[child.Name]), value, $"{path}.");
            }
        }
    }

    /// <summary>
    ///     What an owned entity made in the update gives, by name, or <c>null</c> for one made elsewhere, which does not say.
    /// </summary>
    private static Dictionary<string, Expression>? Given(IReadOnlyNavigation navigation, Expression? source)
    {
        if (source is not MemberInitExpression { NewExpression.Arguments.Count: 0 } written)
        {
            return null;
        }

        var owner = navigation.TargetEntityType;
        var given = new Dictionary<string, Expression>();
        foreach (var binding in written.Bindings)
        {
            var name = binding.Member.Name;
            if (binding is not MemberAssignment assignment)
            {
                throw new NotSupportedException(
                    $"UpdateMany cannot set '{navigation.Name}.{name}' that way: only the assignment of a property is supported.");
            }

            if (owner.FindProperty(name) is null && owner.FindNavigation(name) is null)
            {
                throw new NotSupportedException(
                    $"UpdateMany cannot set '{navigation.Name}.{name}': the model does not map it to the documents of " +
                    $"'{typeof(TEntity).Name}'.");
            }

            given[name] = assignment.Expression;
        }

        return given;
    }

    /// <summary>The side of a conditional that is written: it is what says which values are given.</summary>
    private static Expression Chosen(Expression value)
    {
        return value switch
        {
            ConditionalExpression conditional => Chosen((bool)Evaluate(conditional.Test)! ? conditional.IfTrue : conditional.IfFalse),
            UnaryExpression { NodeType: ExpressionType.Convert } conversion => Chosen(conversion.Operand),
            _ => value,
        };
    }

    private static void Set(BsonDocument values, BsonSerializationInfo field, object? value, string prefix)
    {
        // Literal: a pipeline reads a string that starts with "$", inside a list too, as the name of a field.
        values[$"{prefix}{field.ElementName}"] = new BsonDocument("$literal", field.SerializeValue(value));
    }

    private static object? Evaluate(Expression value)
    {
        return Expression.Lambda<Func<object?>>(Expression.Convert(value, typeof(object))).Compile()();
    }

    /// <summary>Only the entity's own documents, when others share the collection with it.</summary>
    private IEnumerable<FilterDefinition<BsonDocument>> OfType()
    {
        if (_entityType.FindDiscriminatorProperty() is not { } discriminator
            || (_entityType.BaseType is null && _entityType.GetIsDiscriminatorMappingComplete()))
        {
            yield break;
        }

        var field = Field((IBsonDocumentSerializer)_mapping.DocumentSerializer, discriminator.Name);
        var values = _entityType.GetDerivedTypesInclusive()
            .Where(type => !type.IsAbstract())
            .Select(type => field.SerializeValue(type.GetDiscriminatorValue()));
        yield return new BsonDocument(field.ElementName, new BsonDocument("$in", new BsonArray(values)));
    }

    private IEnumerable<Expression<Func<TEntity, bool>>> GlobalFilters()
    {
        var root = _entityType.GetRootType();
#if NET10_0_OR_GREATER
        var filters = root.GetDeclaredQueryFilters().Select(filter => filter.Expression);
#else
        IEnumerable<LambdaExpression?> filters = [root.GetQueryFilter()];
#endif
        foreach (var filter in filters)
        {
            if (filter is not null)
            {
                var entity = Expression.Parameter(typeof(TEntity), "entity");
                yield return Expression.Lambda<Func<TEntity, bool>>(
                    new FilterRewriter(this, filter.Parameters[0], entity).Visit(filter.Body), entity);
            }
        }
    }

    private static BsonSerializationInfo Field(IBsonDocumentSerializer serializer, string property)
    {
        return serializer.TryGetMemberSerializationInfo(property, out var field)
            ? field
            : throw new InvalidOperationException($"The provider does not say how '{property}' is stored.");
    }

    /// <summary>
    ///     A filter of the model says what a query of Entity Framework means by it: the context it names is the one that
    ///     runs, not the one the model was built with, and <c>EF.Property</c> reads a property the entity does not have.
    /// </summary>
    private sealed class FilterRewriter(EntityDocuments<TEntity> documents, ParameterExpression from, ParameterExpression to)
        : ExpressionVisitor
    {
        private static readonly MethodInfo MqlField = typeof(Mql).GetMethod(nameof(Mql.Field))!;

        protected override Expression VisitParameter(ParameterExpression node)
        {
            return node == from ? to : node;
        }

        protected override Expression VisitConstant(ConstantExpression node)
        {
            return node.Value is DbContext && node.Type.IsInstanceOfType(documents._context)
                ? Expression.Constant(documents._context, node.Type)
                : node;
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.DeclaringType != typeof(EF) || node.Method.Name != nameof(EF.Property)
                || node.Arguments is not [ParameterExpression entity, ConstantExpression { Value: string name }] || entity != from)
            {
                return base.VisitMethodCall(node);
            }

            var field = Field((IBsonDocumentSerializer)documents._mapping.DocumentSerializer, name);
            return Expression.Call(MqlField.MakeGenericMethod(typeof(TEntity), node.Type), to,
                Expression.Constant(field.ElementName),
                Expression.Constant(field.Serializer, typeof(IBsonSerializer<>).MakeGenericType(node.Type)));
        }
    }
}

/// <summary>
///     Refuses to compare the order of a property stored as text and not one: the server compares what is stored, where
///     <c>"10"</c> comes before <c>"5"</c>, and a delete would take the wrong documents.
/// </summary>
internal sealed class OrderGuard(IModel model) : ExpressionVisitor
{
    protected override Expression VisitBinary(BinaryExpression node)
    {
        if (node.NodeType is ExpressionType.LessThan or ExpressionType.LessThanOrEqual
            or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual)
        {
            Check(node.Left);
            Check(node.Right);
        }

        return base.VisitBinary(node);
    }

    private void Check(Expression operand)
    {
        while (operand is UnaryExpression { NodeType: ExpressionType.Convert } conversion)
        {
            operand = conversion.Operand;
        }

        if (operand is MemberExpression { Expression: { } owner } member
            && member.Type != typeof(string)
            && model.FindEntityTypes(owner.Type).Any(type => type.FindProperty(member.Member.Name) is { } property && IsText(property)))
        {
            throw new NotSupportedException(
                $"'{member.Member.Name}' is stored as text, and MongoDB would compare its order as text. Compare it for " +
                "equality, or store it as what it is.");
        }
    }

    private static bool IsText(IProperty property)
    {
        return property.GetTypeMapping().Converter?.ProviderClrType == typeof(string)
               || property.GetBsonRepresentation()?.BsonType == BsonType.String;
    }
}

/// <summary>
///     What the provider keeps internal, and the bulk operations cannot do without. It has been the same since 8.4.2 and 10.0.2;
///     a version without it fails them with a <see cref="MissingMethodException" />, which is what the integration tests
///     are there to catch when the provider moves.
/// </summary>
internal static class ProviderInternals
{
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetEntitySerializer")]
    public static extern IBsonSerializer GetEntitySerializer(BsonSerializerFactory factory, IReadOnlyEntityType entityType);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Session")]
    public static extern IClientSessionHandle GetSession(MongoTransaction transaction);
}
