using System;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using eQuantic.Core.Data.EntityFramework.Repository;
using Microsoft.EntityFrameworkCore.Query;

namespace eQuantic.Core.Data.EntityFramework.Relational;

/// <summary>
///     Turns the update of <c>UpdateMany</c> (<c>x =&gt; new Job { State = "done", Attempts = x.Attempts + 1 }</c>)
///     into the setters of Entity Framework's <c>ExecuteUpdate</c>. A value that reads the row is computed by the
///     store, for each row; any other is computed here, once.
/// </summary>
internal static class ExpressionConverter<TEntity>
{
#if NET10_0_OR_GREATER
    public static Action<UpdateSettersBuilder<TEntity>> ConvertExpression(
        Expression<Func<TEntity, TEntity>> updateExpression)
    {
        var parameter = Expression.Parameter(typeof(UpdateSettersBuilder<TEntity>), "e");
        var setters = Expression.Block(typeof(void), Convert(updateExpression, parameter));

        return Expression.Lambda<Action<UpdateSettersBuilder<TEntity>>>(setters, parameter).Compile();
    }

    // SetProperty(Expression<Func<TEntity, TProperty>>, …)
    private static readonly Type Selector = typeof(Expression<>);
#else
    public static Expression<Func<SetPropertyCalls<TEntity>, SetPropertyCalls<TEntity>>> ConvertExpression(
        Expression<Func<TEntity, TEntity>> updateExpression)
    {
        var parameter = Expression.Parameter(typeof(SetPropertyCalls<TEntity>), "e");

        return Expression.Lambda<Func<SetPropertyCalls<TEntity>, SetPropertyCalls<TEntity>>>(
            Convert(updateExpression, parameter), parameter);
    }

    // SetProperty(Func<TEntity, TProperty>, …)
    private static readonly Type Selector = typeof(Func<,>);
#endif

    private static Expression Convert(Expression<Func<TEntity, TEntity>> updateExpression, ParameterExpression setters)
    {
        ArgumentNullException.ThrowIfNull(updateExpression);

        if (updateExpression.Body is not MemberInitExpression { Bindings.Count: > 0 } update)
        {
            throw new NotSupportedException(
                "UpdateMany takes the properties to set as a member initialization, e.g. " +
                "x => new Entity { Status = \"Paid\", Total = x.Total + 1 }.");
        }

        return update.Bindings.Aggregate<MemberBinding, Expression>(setters,
            (calls, binding) => SetProperty(calls, binding, updateExpression.Parameters[0]));
    }

    private static MethodCallExpression SetProperty(Expression setters, MemberBinding binding, ParameterExpression row)
    {
        if (binding is not MemberAssignment { Member: PropertyInfo property } assignment)
        {
            // Left out, it would be a change that UpdateMany reports as done and the store never saw.
            throw new NotSupportedException(
                $"UpdateMany cannot set '{binding.Member.Name}' that way: only the assignment of a property is supported.");
        }

        var selectorType = typeof(Func<,>).MakeGenericType(typeof(TEntity), property.PropertyType);
        var entity = Expression.Parameter(typeof(TEntity), "entity");
        var selector = Expression.Lambda(selectorType, Expression.Property(entity, property), entity);
        var readsTheRow = ParameterReader.Reads(assignment.Expression, row);
        Expression value = readsTheRow
            ? Expression.Lambda(selectorType, assignment.Expression, row)
            : assignment.Expression;

        return Expression.Call(setters, SetPropertyMethod(setters.Type, readsTheRow).MakeGenericMethod(property.PropertyType),
            selector, value);
    }

    private static MethodInfo SetPropertyMethod(Type setters, bool readsTheRow)
    {
        return setters.GetMethods().Single(method =>
            method is { Name: "SetProperty", IsGenericMethodDefinition: true }
            && method.GetParameters() is [var selector, var value]
            && IsSelector(selector.ParameterType)
            && (readsTheRow
                ? IsSelector(value.ParameterType)
                : value.ParameterType == method.GetGenericArguments()[0]));
    }

    private static bool IsSelector(Type type)
    {
        return type.IsGenericType && type.GetGenericTypeDefinition() == Selector;
    }
}
