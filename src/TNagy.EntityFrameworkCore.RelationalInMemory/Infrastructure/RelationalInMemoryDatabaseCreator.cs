using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;
using MigrationsReferentialAction = Microsoft.EntityFrameworkCore.Migrations.ReferentialAction;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>
/// Creates and drops the in-memory database and its tables. The tables are built directly from the
/// relational model, so no DDL is generated or parsed.
/// </summary>
public sealed class RelationalInMemoryDatabaseCreator : RelationalDatabaseCreator
{
    private readonly RelationalInMemoryOptionsExtension _options;

    /// <summary>Creates the creator.</summary>
    public RelationalInMemoryDatabaseCreator(
        RelationalDatabaseCreatorDependencies dependencies,
        IRelationalConnection connection)
        : base(dependencies)
    {
        _options = connection is RelationalInMemoryRelationalConnection inMemory
            ? inMemory.Options
            : throw new InvalidOperationException("The RelationalInMemory database creator requires the RelationalInMemory connection.");
    }

    /// <inheritdoc />
    public override bool Exists() =>
        _options.Anonymous is { } anonymous
            ? anonymous.HasTables()
            : RelationalInMemoryDatabase.Exists(_options.DatabaseName);

    /// <inheritdoc />
    public override void Create() => _ = _options.Database;

    /// <inheritdoc />
    public override void Delete()
    {
        if (_options.Anonymous is { } anonymous)
        {
            anonymous.Reset();
        }
        else
        {
            RelationalInMemoryDatabase.Drop(_options.DatabaseName);
        }
    }

    /// <inheritdoc />
    public override bool HasTables() => _options.Database.HasTables();

    /// <inheritdoc />
    public override bool EnsureCreated()
    {
        RequireWritableForNewTables();
        Create();
        if (!_options.Database.CreateTables(TableDefinitions()))
        {
            return false;
        }

        InsertSeedData();
        return true;
    }

    /// <inheritdoc />
    public override Task<bool> EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(EnsureCreated());
    }

    /// <inheritdoc />
    public override void CreateTables()
    {
        RequireWritableForNewTables();
        if (_options.Database.CreateTables(TableDefinitions()))
        {
            InsertSeedData();
        }
    }

    /// <summary>
    /// Inserts the rows given by HasData, as the Migrations path does for a new table. The differ produces the insert
    /// operations of the model; the Migrations SQL generator writes them in this dialect, and the connection runs them.
    /// </summary>
    private void InsertSeedData()
    {
        var designModel = Dependencies.CurrentContext.Context.GetService<IDesignTimeModel>().Model;
        var operations = Dependencies.ModelDiffer.GetDifferences(null, designModel.GetRelationalModel())
            .OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.InsertDataOperation>()
            .Cast<Microsoft.EntityFrameworkCore.Migrations.Operations.MigrationOperation>()
            .ToList();
        if (operations.Count == 0)
        {
            return;
        }

        var commands = Dependencies.MigrationsSqlGenerator.Generate(operations, designModel);
        Dependencies.MigrationCommandExecutor.ExecuteNonQuery(commands, Dependencies.Connection);
    }

    /// <summary>
    /// Creating tables is DDL, which a read-only database refuses. Tables that already exist are left alone, as EnsureCreated
    /// does, so no error is raised for them.
    /// </summary>
    private void RequireWritableForNewTables()
    {
        if (_options.ReadOnly is not null && !_options.Database.HasTables()
            && _options.ReadOnly.CheckWrite("CREATE TABLE", _options.Compatibility) is { } error)
        {
            throw error;
        }
    }

    /// <inheritdoc />
    public override Task CreateTablesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CreateTables();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override Task<bool> ExistsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Exists());
    }

    /// <inheritdoc />
    public override Task<bool> HasTablesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(HasTables());
    }

    /// <inheritdoc />
    public override Task CreateAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Create();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override Task DeleteAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Delete();
        return Task.CompletedTask;
    }

    /// <summary>The engine table definitions of the context's model.</summary>
    private IReadOnlyList<TableDef> TableDefinitions()
    {
        // The schema is built from the design-time model: the read-optimized runtime model does not keep check constraints.
        var model = Dependencies.CurrentContext.Context.GetService<IDesignTimeModel>().Model;
        return BuildDefinitions(model.GetRelationalModel(), _options.Compatibility);
    }

    /// <summary>Translates the relational model into engine table definitions.</summary>
    internal static IReadOnlyList<TableDef> BuildDefinitions(IRelationalModel model, RelationalInMemoryCompatibility compatibility) =>
        model.Tables.Select(table => BuildTable(table, compatibility)).ToList();

    /// <summary>
    /// The database default of a column: the SQL expression when the model gives one, otherwise the constant.
    /// Null when the column has no default.
    /// </summary>
    private static Expr? DefaultOf(IColumn column, RelationalInMemoryCompatibility compatibility)
    {
        if (column.DefaultValueSql is { } sql)
        {
            return Parser.ParseExpression(sql, compatibility);
        }

        return column.DefaultValue is { } value ? new Literal(value) : null;
    }

    private static TableDef BuildTable(ITable table, RelationalInMemoryCompatibility compatibility)
    {
        // Affinity depends on the dialect (SQLite maps NUMERIC to NUMERIC affinity; the others keep exact decimals as text),
        // and this runs outside any statement, so the table's own dialect is entered here.
        using var dialect = DialectScope.Enter(compatibility);
        var columns = table.Columns.Select(column => new ColumnDef(
            column.Name,
            StoreTypes.AffinityOf(column.StoreType),
            NotNull: !column.IsNullable,
            Autoincrement: IsAutoincrement(table, column),
            StoreType: column.StoreType,
            MaxLength: StoreTypes.MaxLengthOf(column.StoreType))
        {
            Default = DefaultOf(column, compatibility),
            DefaultSql = column.DefaultValueSql,
        }).ToList();

        var primaryKey = table.PrimaryKey?.Columns.Select(c => c.Name).ToArray();

        var foreignKeys = table.ForeignKeyConstraints.Select(fk => new ForeignKeyDef(
            fk.Columns.Select(c => c.Name).ToArray(),
            fk.PrincipalTable.Name,
            fk.PrincipalColumns.Select(c => c.Name).ToArray(),
            ActionOf(fk.OnDeleteAction))).ToList();

        var checks = table.CheckConstraints.Select(check => new CheckDef(check.Name!, check.Sql)
        {
            Expression = Parser.ParseExpression(check.Sql, compatibility),
        }).ToList();

        var indexes = new List<IndexDef>();
        foreach (var unique in table.UniqueConstraints)
        {
            indexes.Add(new IndexDef(unique.Name!, unique.Columns.Select(c => c.Name).ToArray(), Unique: true, FilterSql: null));
        }

        foreach (var index in table.Indexes)
        {
            var descending = index.IsDescending is { } flags && flags.Any(d => d) ? flags.ToArray() : null;
            indexes.Add(new IndexDef(index.Name!, index.Columns.Select(c => c.Name).ToArray(), index.IsUnique, index.Filter, descending)
            {
                Filter = index.Filter is null ? null : Parser.ParseExpression(index.Filter, compatibility),
            });
        }

        return new TableDef(table.Name, columns, primaryKey, foreignKeys, checks, indexes);
    }

    private static bool IsAutoincrement(ITable table, IColumn column) =>
        table.PrimaryKey is { Columns.Count: 1 } pk
        && pk.Columns.Contains(column)
        && StoreTypes.AffinityOf(column.StoreType) == ColumnAffinity.Integer
        && column.PropertyMappings.Any(m => m.Property.ValueGenerated == ValueGenerated.OnAdd);

    private static ReferentialAction ActionOf(MigrationsReferentialAction action) => action switch
    {
        MigrationsReferentialAction.Cascade => ReferentialAction.Cascade,
        MigrationsReferentialAction.SetNull => ReferentialAction.SetNull,
        MigrationsReferentialAction.Restrict => ReferentialAction.Restrict,
        _ => ReferentialAction.NoAction,
    };
}
