using System.Linq.Expressions;

namespace RowAccess.EntityFrameworkCore;

/// <summary>Replaces a lambda parameter with another expression.</summary>
internal sealed class ParameterReplacer(ParameterExpression from, Expression to) : ExpressionVisitor
{
    protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
}
