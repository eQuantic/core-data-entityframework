using System.Linq.Expressions;

namespace eQuantic.Core.Data.EntityFramework.Repository;

/// <summary>Tells whether an expression reads a parameter, which is what a value computed from a row does.</summary>
internal sealed class ParameterReader : ExpressionVisitor
{
    private readonly ParameterExpression _parameter;
    private bool _found;

    private ParameterReader(ParameterExpression parameter)
    {
        _parameter = parameter;
    }

    public static bool Reads(Expression expression, ParameterExpression parameter)
    {
        var reader = new ParameterReader(parameter);
        reader.Visit(expression);
        return reader._found;
    }

    protected override Expression VisitParameter(ParameterExpression node)
    {
        _found |= node == _parameter;
        return node;
    }
}
