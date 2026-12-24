using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;

namespace RowAccess.EntityFrameworkCore;

/// <content>Batches the existence checks that only differ in one compared value.</content>
internal static partial class RowEvaluator
{
    /// <summary>
    /// Subqueries <c>source.Any(s =&gt; c1 &amp;&amp; ... &amp;&amp; s.Member == constant)</c> that only differ in the constant, such as the
    /// scope check of many new rows. They run as <c>source.Where(s =&gt; c1 &amp;&amp; ... &amp;&amp; values.Contains(s.Member)).Select(s =&gt;
    /// s.Member).Distinct()</c>. Only key-like types (integers, enums, Guid, bool) are batched here, because the database compares
    /// strings, decimals or dates by its own rules and matching the returned values in memory would not always give the
    /// answer of the per-row query; those checks run together in <see cref="AnyManyAsync"/> instead.
    /// </summary>
    private sealed class Batch
    {
        private static readonly MethodInfo AnyMethod = typeof(Queryable).GetMethods()
            .Single(m => m.Name == nameof(Queryable.Any) && m.GetParameters().Length == 2);
        private static readonly MethodInfo DistinctMethod = typeof(Queryable).GetMethods()
            .Single(m => m.Name == nameof(Queryable.Distinct) && m.GetParameters().Length == 1);
        private static readonly MethodInfo ListMethod = typeof(Batch).GetMethod(nameof(ListAsync), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly ConcurrentDictionary<Type, ParameterExpression> Placeholders = new();

        private readonly Expression _source;
        private readonly ParameterExpression _parameter;
        private readonly Expression? _rest;
        private readonly Expression _member;

        private Batch(Expression source, ParameterExpression parameter, Expression? rest, Expression member)
        {
            _source = source;
            _parameter = parameter;
            _rest = rest;
            _member = member;
        }

        public List<(ParameterExpression Slot, object? Value, Expression Query)> Slots { get; } = [];

        public static bool TryDecompose(Expression query, out Expression template, out object? value, out Batch batch)
        {
            template = null!;
            value = null;
            batch = null!;
            if (query is not MethodCallExpression { Method.IsGenericMethod: true } any
                || any.Method.GetGenericMethodDefinition() != AnyMethod
                || StripQuote(any.Arguments[1]) is not LambdaExpression { Parameters.Count: 1 } lambda)
            {
                return false;
            }

            var s = lambda.Parameters[0];
            var conjuncts = new List<Expression>();
            Flatten(lambda.Body, conjuncts);
            var index = -1;
            Expression? member = null, constantSide = null;
            for (var i = 0; i < conjuncts.Count; i++)
            {
                if (conjuncts[i] is not BinaryExpression { NodeType: ExpressionType.Equal } eq)
                {
                    continue;
                }

                var (m, c) = StripConvert(eq.Right) is ConstantExpression ? (eq.Left, eq.Right)
                    : StripConvert(eq.Left) is ConstantExpression ? (eq.Right, eq.Left)
                    : (null, null);
                if (m is null || c is null || ((ConstantExpression)StripConvert(c)).Value is null || !Uses(m, s) || !IsKeyLike(m.Type))
                {
                    continue;
                }

                if (index >= 0)
                {
                    return false;
                }

                (index, member, constantSide) = (i, m, c);
            }

            if (index < 0)
            {
                return false;
            }

            value = Expression.Lambda<Func<object?>>(Expression.Convert(constantSide!, typeof(object))).Compile(preferInterpretation: true)();
            if (value is null)
            {
                return false;
            }

            Expression? rest = null;
            for (var i = 0; i < conjuncts.Count; i++)
            {
                if (i != index)
                {
                    rest = rest is null ? conjuncts[i] : Expression.AndAlso(rest, conjuncts[i]);
                }
            }

            var placeholder = Placeholders.GetOrAdd(member!.Type, t => Expression.Parameter(t, "value"));
            var match = Expression.Equal(member, placeholder);
            var templateBody = rest is null ? match : Expression.AndAlso(rest, match);
            template = Expression.Call(any.Method, any.Arguments[0], Expression.Quote(Expression.Lambda(templateBody, s)));
            batch = new Batch(any.Arguments[0], s, rest, member);
            return true;
        }

        public async Task<List<object?>> MatchingValuesAsync(DbContext db, object?[] values, bool isAsync, CancellationToken ct)
        {
            var array = Array.CreateInstance(_member.Type, values.Length);
            for (var i = 0; i < values.Length; i++)
            {
                array.SetValue(values[i], i);
            }

            var box = Activator.CreateInstance(typeof(Box<>).MakeGenericType(array.GetType()), array)!;
            var contains = Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [_member.Type],
                Expression.Property(Expression.Constant(box), nameof(Box<object>.Value)), _member);
            var condition = _rest is null ? (Expression)contains : Expression.AndAlso(_rest, contains);
            var elementType = _parameter.Type;
            var where = Expression.Call(typeof(Queryable), nameof(Queryable.Where), [elementType], _source,
                Expression.Quote(Expression.Lambda(condition, _parameter)));
            var select = Expression.Call(typeof(Queryable), nameof(Queryable.Select), [elementType, _member.Type], where,
                Expression.Quote(Expression.Lambda(_member, _parameter)));
            var distinct = Expression.Call(DistinctMethod.MakeGenericMethod(_member.Type), select);
            return await ((Task<List<object?>>)ListMethod.MakeGenericMethod(_member.Type).InvokeDirect(null, db, distinct, isAsync, ct)!)
                .ConfigureAwait(false);
        }

        private static async Task<List<object?>> ListAsync<T>(DbContext db, Expression query, bool isAsync, CancellationToken ct)
        {
            var items = db.GetService<IAsyncQueryProvider>().CreateQuery<T>(query);
            var list = isAsync ? await items.ToListAsync(ct).ConfigureAwait(false) : items.ToList();
            return list.Select(v => (object?)v).ToList();
        }

        private static void Flatten(Expression e, List<Expression> into)
        {
            if (e is BinaryExpression { NodeType: ExpressionType.AndAlso } and)
            {
                Flatten(and.Left, into);
                Flatten(and.Right, into);
            }
            else
            {
                into.Add(e);
            }
        }

        private static Expression StripQuote(Expression e) => e is UnaryExpression { NodeType: ExpressionType.Quote } q ? q.Operand : e;

        private static Expression StripConvert(Expression e)
        {
            while (e is UnaryExpression { NodeType: ExpressionType.Convert } u)
            {
                e = u.Operand;
            }

            return e;
        }

        private static bool IsKeyLike(Type type)
        {
            var t = Nullable.GetUnderlyingType(type) ?? type;
            if (t.IsEnum)
            {
                t = Enum.GetUnderlyingType(t);
            }

            return t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte) || t == typeof(sbyte)
                   || t == typeof(uint) || t == typeof(ulong) || t == typeof(ushort) || t == typeof(Guid) || t == typeof(bool);
        }

        private static bool Uses(Expression e, ParameterExpression p)
        {
            var finder = new ParameterFinder(p);
            finder.Visit(e);
            return finder.Found;
        }

        private sealed class ParameterFinder(ParameterExpression p) : ExpressionVisitor
        {
            public bool Found { get; private set; }

            protected override Expression VisitParameter(ParameterExpression node)
            {
                Found |= node == p;
                return node;
            }
        }
    }
}
