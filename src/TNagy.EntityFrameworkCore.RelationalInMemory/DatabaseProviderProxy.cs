using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.EntityFrameworkCore.Storage;

namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// Wraps the database provider so that <c>Database.ProviderName</c> reports this provider rather than
/// the SQLite engine underneath. Every other member is forwarded unchanged.
/// </summary>
internal class DatabaseProviderProxy : DispatchProxy
{
    /// <summary>The name reported by <c>Database.ProviderName</c>.</summary>
    internal const string ProviderName = "TNagy.EntityFrameworkCore.RelationalInMemory";

    private IDatabaseProvider _inner = null!;

    internal static IDatabaseProvider Wrap(IDatabaseProvider inner)
    {
        var proxy = (DatabaseProviderProxy)(object)DispatchProxy.Create<IDatabaseProvider, DatabaseProviderProxy>();
        proxy._inner = inner;
        return (IDatabaseProvider)(object)proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);

        if (targetMethod.Name == "get_" + nameof(IDatabaseProvider.Name))
        {
            return ProviderName;
        }

        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}
