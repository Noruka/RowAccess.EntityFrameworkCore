using System.Linq.Expressions;

namespace RowAccess.EntityFrameworkCore;

internal static class PropertySelector
{
    /// <summary>Returns the name of a direct property selector such as <c>x =&gt; x.Property</c>.</summary>
    public static string Name(LambdaExpression selector, string parameterName)
    {
        var body = selector.Body is UnaryExpression { NodeType: ExpressionType.Convert } convert ? convert.Operand : selector.Body;
        return body is MemberExpression member && member.Expression == selector.Parameters[0]
            ? member.Member.Name
            : throw new ArgumentException("The selector must be a direct property of the entity (x => x.Property).", parameterName);
    }
}
