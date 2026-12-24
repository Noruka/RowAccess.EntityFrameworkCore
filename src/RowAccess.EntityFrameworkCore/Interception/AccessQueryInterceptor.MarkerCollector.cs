using System.Linq.Expressions;
using System.Reflection;

namespace RowAccess.EntityFrameworkCore;

/// <content>Collects what the markers of a query declare.</content>
public sealed partial class AccessQueryInterceptor
{
    private sealed class MarkerCollector : ExpressionVisitor
    {
        private readonly Dictionary<Type, HashSet<string>> _denied = new();

        public HashSet<Expression> GuardedRoots { get; } = new(ReferenceEqualityComparer.Instance);
        /// <summary>The filter of each navigation target, by type. Within one query the subject is the same.</summary>
        public Dictionary<Type, LambdaExpression> Navs { get; } = new();
        /// <summary>
        /// The types bound into DTOs or handed to client code: member assignments, constructor arguments of types that are not
        /// anonymous, and the arguments and instance of methods that are not LINQ or EF Core operators.
        /// </summary>
        public List<Type> Bound { get; } = [];

        /// <summary>
        /// The denied columns of every guarded type that <paramref name="t"/> can hold or be held by (its hierarchy, its
        /// interfaces, object), matched by name; <see langword="null"/> if no guarded type is related.
        /// </summary>
        public IReadOnlySet<string>? DeniedFor(Type t)
        {
            HashSet<string>? result = null;
            foreach (var (type, set) in _denied)
            {
                if (type.IsAssignableFrom(t) || t.IsAssignableFrom(type))
                {
                    (result ??= []).UnionWith(set);
                }
            }

            return result;
        }

        private static LambdaExpression Unquote(Expression arg)
            => (LambdaExpression)(arg is UnaryExpression { NodeType: ExpressionType.Quote } q ? q.Operand : arg);

        private void AddDenied(Type t, LambdaExpression lambda)
        {
            if (!_denied.TryGetValue(t, out var set))
            {
                _denied[t] = set = new HashSet<string>();
            }

            if (lambda.Body is NewArrayExpression arr)
            {
                foreach (var item in arr.Expressions)
                {
                    var e = item is UnaryExpression { NodeType: ExpressionType.Convert } c ? c.Operand : item;
                    if (e is MemberExpression m)
                    {
                        set.Add(m.Member.Name);
                    }
                }
            }
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (IsAnyGuard(node))
            {
                AddDenied(node.Method.GetGenericArguments()[0], Unquote(node.Arguments[1]));
                if (Unquote(node.Arguments[2]).Body is NewArrayExpression navs)
                {
                    foreach (var item in navs.Expressions)
                    {
                        if (item is MethodCallExpression nav && IsMarker(nav, AccessMarkers.NavMethod))
                        {
                            var target = nav.Method.GetGenericArguments()[1];
                            Navs.TryAdd(target, Unquote(nav.Arguments[1]));
                            AddDenied(target, Unquote(nav.Arguments[2]));
                        }
                    }
                }

                MarkRoot(node.Arguments[0]);
            }
            else if (IsMarker(node, AccessMarkers.InternalMethod))
            {
                MarkRoot(node.Arguments[0]);
            }
            else if (IsClientMethod(node.Method))
            {
                node.Arguments.ToList().ForEach(AddBound);
                if (node.Object is { } instance)
                {
                    AddBound(instance);
                }
            }

            return base.VisitMethodCall(node);
        }

        // User-defined operators and conversions run on the client like any other client method.
        protected override Expression VisitUnary(UnaryExpression node)
        {
            if (IsClientMethod(node.Method))
            {
                AddBound(node.Operand);
            }

            return base.VisitUnary(node);
        }

        protected override Expression VisitBinary(BinaryExpression node)
        {
            if (IsClientMethod(node.Method))
            {
                AddBound(node.Left);
                AddBound(node.Right);
            }

            return base.VisitBinary(node);
        }

        /// <summary>
        /// A method that may run on the client with whole entities. Translatable methods (string, Math...) only receive
        /// columns, so binding their arguments costs nothing.
        /// </summary>
        private static bool IsClientMethod(MethodInfo? method)
            => method?.DeclaringType is { } declaring && declaring != typeof(Queryable) && declaring != typeof(Enumerable)
               && declaring != typeof(AccessMarkers) && !IsEfCoreAssembly(declaring.Assembly.GetName().Name);

        // EF Core's own assemblies, not namespaces: any library can declare a type in a Microsoft.EntityFrameworkCore namespace.
        private static bool IsEfCoreAssembly(string? name)
            => name is "Microsoft.EntityFrameworkCore"
               || name?.StartsWith("Microsoft.EntityFrameworkCore.", StringComparison.Ordinal) == true;

        // A delegate invoked in the query, for example a captured Func<Order, string>, runs on the client with its arguments.
        protected override Expression VisitInvocation(InvocationExpression node)
        {
            node.Arguments.ToList().ForEach(AddBound);
            return base.VisitInvocation(node);
        }

        protected override MemberAssignment VisitMemberAssignment(MemberAssignment node)
        {
            AddBound(node.Expression);
            return base.VisitMemberAssignment(node);
        }

        protected override Expression VisitNew(NewExpression node)
        {
            if (!IsAnonymous(node.Type))
            {
                node.Arguments.ToList().ForEach(AddBound);
            }

            return base.VisitNew(node);
        }

        /// <summary>
        /// Binds a value with its own type, also when boxed to object, and each branch of a conditional or coalesce. What is
        /// still typed as object is bound as object, which <see cref="DeniedFor"/> relates to every guarded type.
        /// </summary>
        private void AddBound(Expression e)
        {
            switch (StripConvert(e))
            {
                case ConditionalExpression c:
                    AddBound(c.IfTrue);
                    AddBound(c.IfFalse);
                    break;
                case BinaryExpression { NodeType: ExpressionType.Coalesce } b:
                    AddBound(b.Left);
                    AddBound(b.Right);
                    break;
                case NewArrayExpression array: // params object[], for example string.Format with four or more values
                    array.Expressions.ToList().ForEach(AddBound);
                    break;
                case ConstantExpression:
                    break;
                case var value:
                    Bound.Add(value.Type);
                    break;
            }
        }

        private void MarkRoot(Expression e)
        {
            while (e is MethodCallExpression mc && mc.Arguments.Count > 0)
            {
                e = mc.Arguments[0];
            }

            GuardedRoots.Add(e);
        }
    }
}
