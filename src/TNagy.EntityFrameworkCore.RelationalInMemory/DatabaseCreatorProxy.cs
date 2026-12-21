using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// Wraps a database creator so that <c>EnsureDeleted</c> really discards the in-memory database.
/// Every other call is forwarded to the wrapped creator unchanged.
/// </summary>
/// <remarks>
/// The database name is read from the current context when <c>EnsureDeleted</c> runs, not when the
/// service is built. EF caches service providers and shares them across contexts, so binding the name
/// at build time would pin the wrong database.
/// </remarks>
/// <typeparam name="TService">The creator interface being wrapped.</typeparam>
internal class DatabaseCreatorProxy<TService> : DispatchProxy where TService : class
{
    private TService _inner = null!;
    private IServiceProvider _scope = null!;

    internal static TService Wrap(TService inner, IServiceProvider scope)
    {
        var proxy = (DatabaseCreatorProxy<TService>)(object)DispatchProxy.Create<TService, DatabaseCreatorProxy<TService>>();
        proxy._inner = inner;
        proxy._scope = scope;
        return (TService)(object)proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);

        switch (targetMethod.Name)
        {
            case nameof(IDatabaseCreator.EnsureDeleted):
                return CurrentExtension().Discard();

            case nameof(IDatabaseCreator.EnsureDeletedAsync):
                return Task.FromResult(CurrentExtension().Discard());

            case nameof(IDatabaseCreator.EnsureCreated):
                return WithSchemaGate(() => InvokeInner(targetMethod, args));

            case nameof(IDatabaseCreator.EnsureCreatedAsync):
                return WithSchemaGateAsync(() => (Task<bool>)InvokeInner(targetMethod, args)!, args);
        }

        return InvokeInner(targetMethod, args);
    }

    private object? InvokeInner(MethodInfo targetMethod, object?[]? args)
    {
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

    private bool WithSchemaGate(Func<object?> create)
    {
        if (SchemaGateState.Held.Value)
        {
            return (bool)create()!;
        }

        var gate = RelationalInMemoryDatabase.SchemaGate(CurrentExtension().DatabaseName);
        gate.Wait();
        SchemaGateState.Held.Value = true;
        try
        {
            return (bool)create()!;
        }
        finally
        {
            SchemaGateState.Held.Value = false;
            gate.Release();
        }
    }

    private async Task<bool> WithSchemaGateAsync(Func<Task<bool>> create, object?[]? args)
    {
        if (SchemaGateState.Held.Value)
        {
            return await create();
        }

        var cancellationToken = args is { Length: > 0 } && args[0] is CancellationToken token ? token : default;
        var gate = RelationalInMemoryDatabase.SchemaGate(CurrentExtension().DatabaseName);
        await gate.WaitAsync(cancellationToken);
        SchemaGateState.Held.Value = true;
        try
        {
            return await create();
        }
        finally
        {
            SchemaGateState.Held.Value = false;
            gate.Release();
        }
    }

    private RelationalInMemoryOptionsExtension CurrentExtension()
    {
        var context = ((ICurrentDbContext)_scope.GetService(typeof(ICurrentDbContext))!).Context;
        var options = ((IInfrastructure<IServiceProvider>)context).Instance.GetService(typeof(IDbContextOptions)) as IDbContextOptions;

        return options?.FindExtension<RelationalInMemoryOptionsExtension>()
            ?? throw new InvalidOperationException("This operation requires a context configured with UseRelationalInMemory.");
    }
}

/// <summary>
/// Tracks whether the current async flow already holds a schema gate. Kept in a non-generic class:
/// a static field on a generic type is separate for each closed type, which would hide the flag from
/// the other creator proxy.
/// </summary>
internal static class SchemaGateState
{
    public static readonly AsyncLocal<bool> Held = new();
}
