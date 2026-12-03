using System.Linq.Expressions;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace EntityFrameworkCore.Locking.SqlServer;

internal sealed record LockRequest(string Entity, string? Navigation, bool Table, int Mode, int Wait);

internal static class LockMetadata
{
    internal const string LockPrefix = "EFLSS_LOCK:";
    internal const string TimeoutPrefix = "EFLSS_TIMEOUT:";

    internal static IQueryable<T> Add<T>(IQueryable<T> source, string? navigation, bool table, int mode, int wait)
        where T : class
    {
        var entity = typeof(T).FullName ?? throw new ArgumentException("The root entity must have a CLR name.");
        var request = new LockRequest(entity, navigation, table, mode, wait);
        return source.TagWith(LockPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request))));
    }

    internal static string NavigationName(LambdaExpression navigation)
    {
        Expression body = navigation.Body;
        while (body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary)
            body = unary.Operand;
        if (body is not MemberExpression { Expression: ParameterExpression parameter } member ||
            parameter != navigation.Parameters[0])
            throw new ArgumentException("Select one direct mapped navigation.", nameof(navigation));
        return member.Member.Name;
    }

    internal sealed class RemoveTimeoutTags : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.DeclaringType == typeof(TimeoutExtensions) &&
                node.Method.Name == nameof(TimeoutExtensions.WithLockTimeout))
                return Visit(node.Arguments[0]);
            if (node.Method.DeclaringType == typeof(EntityFrameworkQueryableExtensions) &&
                node.Method.Name == nameof(EntityFrameworkQueryableExtensions.TagWith) &&
                node.Arguments[1] is ConstantExpression { Value: string tag } &&
                tag.StartsWith(TimeoutPrefix, StringComparison.Ordinal))
                return Visit(node.Arguments[0]);
            return base.VisitMethodCall(node);
        }
    }
}
