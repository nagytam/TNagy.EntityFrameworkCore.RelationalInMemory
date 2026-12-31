using Microsoft.EntityFrameworkCore.Diagnostics;
// EF marks some relational services experimental (EF9002, EF9100) and keeps the query factories internal (EF1001).
// A relational provider must register them, so the diagnostics are expected here.
#pragma warning disable EF1001, EF9002, EF9100

using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;
using TNagy.EntityFrameworkCore.RelationalInMemory.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.EntityFrameworkCore.Update;
using Microsoft.Extensions.DependencyInjection;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>Registers the RelationalInMemory provider's services with Entity Framework Core.</summary>
public static class RelationalInMemoryServiceCollectionExtensions
{
    /// <summary>Adds the services the RelationalInMemory provider needs.</summary>
    public static IServiceCollection AddEntityFrameworkRelationalInMemory(this IServiceCollection serviceCollection)
    {
        ArgumentNullException.ThrowIfNull(serviceCollection);

        var builder = new EntityFrameworkRelationalServicesBuilder(serviceCollection)
            // Provider-specific services.
            .TryAdd<LoggingDefinitions, RelationalInMemoryLoggingDefinitions>()
            .TryAdd<IDatabaseProvider, RelationalInMemoryDatabaseProvider>()
            .TryAdd<IRelationalTypeMappingSource, RelationalInMemoryTypeMappingSource>()
            .TryAdd<ISqlGenerationHelper, RelationalInMemorySqlGenerationHelper>()
            .TryAdd<IRelationalConnection, RelationalInMemoryRelationalConnection>()
            .TryAdd<IRelationalDatabaseCreator, RelationalInMemoryDatabaseCreator>()
            .TryAdd<IUpdateSqlGenerator, RelationalInMemoryUpdateSqlGenerator>()
            // Relational defaults the provider uses unchanged.
            .TryAdd<IModificationCommandBatchFactory, RelationalInMemoryModificationCommandBatchFactory>()
            .TryAdd<IQuerySqlGeneratorFactory, RelationalInMemoryQuerySqlGeneratorFactory>()
            .TryAdd<IRelationalCommandBuilderFactory, RelationalCommandBuilderFactory>()
            .TryAdd<IRelationalQueryStringFactory, RelationalQueryStringFactory>()
            .TryAdd<IRelationalTransactionFactory, RelationalTransactionFactory>()
            .TryAdd<IParameterNameGeneratorFactory, ParameterNameGeneratorFactory>()
            .TryAdd<ISqlExpressionFactory, SqlExpressionFactory>()
            .TryAdd<ISqlAliasManagerFactory, SqlAliasManagerFactory>()
            .TryAdd<IRelationalSqlTranslatingExpressionVisitorFactory, RelationalSqlTranslatingExpressionVisitorFactory>()
            .TryAdd<IRelationalParameterBasedSqlProcessorFactory, RelationalParameterBasedSqlProcessorFactory>()
            .TryAdd<IRelationalLiftableConstantFactory, RelationalLiftableConstantFactory>()
            .TryAdd<IMemberTranslatorProvider, RelationalMemberTranslatorProvider>()
            .TryAdd<IMethodCallTranslatorProvider, RelationalMethodCallTranslatorProvider>()
            .TryAdd<IAggregateMethodCallTranslatorProvider, RelationalAggregateMethodCallTranslatorProvider>()
            .TryAdd<IRelationalAnnotationProvider, RelationalAnnotationProvider>()
            .TryAdd<IMigrationsAnnotationProvider, MigrationsAnnotationProvider>()
            .TryAdd<IProviderConventionSetBuilder, RelationalInMemoryConventionSetBuilder>()
            .TryAdd<IModelRuntimeInitializer, RelationalModelRuntimeInitializer>()
            .TryAdd<IModelValidator, RelationalModelValidator>()
            // Migrations: the history table and the SQL that each operation becomes.
            .TryAdd<IHistoryRepository, RelationalInMemoryHistoryRepository>()
            .TryAdd<IMigrationsSqlGenerator, RelationalInMemoryMigrationsSqlGenerator>();

        builder.TryAddCoreServices();

        // string.Contains, StartsWith and EndsWith: EF Core's own translator does not produce LIKE for them here.
        serviceCollection.TryAddEnumerable(
            ServiceDescriptor.Scoped<IMethodCallTranslatorPlugin, RelationalInMemoryStringLikeTranslatorPlugin>());

        // Contains over a string[] column: value = ANY(column).
        serviceCollection.TryAddEnumerable(
            ServiceDescriptor.Scoped<IMethodCallTranslatorPlugin, RelationalInMemoryArrayContainsPlugin>());

        // ToString() on an integer or Nullable<int> column: CAST to text. EF Core has no translation for it here.
        serviceCollection.TryAddEnumerable(
            ServiceDescriptor.Scoped<IMethodCallTranslatorPlugin, RelationalInMemoryIntegerToStringPlugin>());

        // Primitive collection columns (string[]): the query translator reads them as tables.
        serviceCollection.Replace(ServiceDescriptor.Scoped<IQueryableMethodTranslatingExpressionVisitorFactory, RelationalInMemoryQueryableMethodTranslatingExpressionVisitorFactory>());


        return serviceCollection;
    }
}
