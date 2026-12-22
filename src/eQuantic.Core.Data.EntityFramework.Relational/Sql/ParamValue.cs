using System.Runtime.CompilerServices;

namespace eQuantic.Core.Data.EntityFramework.Relational.Sql;

/// <summary>
///     A named (or positional) parameter value carried through the relational SQL executor. Values
///     flow into commands as <see cref="System.Data.Common.DbParameter" />s and are never interpolated
///     into the SQL text.
/// </summary>
/// <remarks>
///     Rehomed into the Relational provider from the removed <c>eQuantic.Core.Data.Repository.Sql</c>
///     namespace (dropped in eQuantic.Core.Data v5).
/// </remarks>
public sealed class ParamValue
{
    public string Name { get; }
    public object Value { get; }

    private ParamValue(string name, object value) : this(value)
    {
        Name = name;
    }

    private ParamValue(object value)
    {
        Value = value;
    }

    public static ParamValue Create(string name, object value) => new ParamValue(name, value);
    public static ParamValue Create(object value) => new ParamValue(value);

    /// <summary>
    ///     The same name with the same value is the same parameter. Without a name a parameter is its position, so two
    ///     of them are two, whatever they hold.
    /// </summary>
    public override bool Equals(object obj)
    {
        return ReferenceEquals(this, obj)
               || (obj is ParamValue other && !string.IsNullOrEmpty(Name) && other.Name == Name && Equals(other.Value, Value));
    }

    public override int GetHashCode()
    {
        return string.IsNullOrEmpty(Name) ? RuntimeHelpers.GetHashCode(this) : (Name, Value).GetHashCode();
    }
}
