using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>
/// Generates the SQL of migration operations for the emulated dialect. Most operations use the relational defaults, which
/// the engine parses (CREATE, DROP, ADD and DROP CONSTRAINT, CREATE and DROP INDEX, and the data operations). The operations
/// the defaults do not write, or write for another dialect, are written here in the form the engine runs: column and
/// table renames, and the ALTER COLUMN changes of type, nullability and default.
/// </summary>
public sealed class RelationalInMemoryMigrationsSqlGenerator : MigrationsSqlGenerator
{
    /// <summary>Creates the generator.</summary>
    public RelationalInMemoryMigrationsSqlGenerator(MigrationsSqlGeneratorDependencies dependencies)
        : base(dependencies)
    {
    }

    /// <inheritdoc />
    protected override void Generate(RenameColumnOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        var helper = Dependencies.SqlGenerationHelper;
        builder
            .Append("ALTER TABLE ").Append(helper.DelimitIdentifier(operation.Table, operation.Schema))
            .Append(" RENAME COLUMN ").Append(helper.DelimitIdentifier(operation.Name))
            .Append(" TO ").Append(helper.DelimitIdentifier(operation.NewName));
        Finish(builder);
    }

    /// <inheritdoc />
    protected override void Generate(RenameTableOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        var helper = Dependencies.SqlGenerationHelper;
        builder
            .Append("ALTER TABLE ").Append(helper.DelimitIdentifier(operation.Name, operation.Schema))
            .Append(" RENAME TO ").Append(helper.DelimitIdentifier(operation.NewName ?? operation.Name));
        Finish(builder);
    }

    /// <inheritdoc />
    protected override void Generate(RenameIndexOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        var helper = Dependencies.SqlGenerationHelper;
        builder
            .Append("ALTER INDEX ").Append(helper.DelimitIdentifier(operation.Name, operation.Schema))
            .Append(" RENAME TO ").Append(helper.DelimitIdentifier(operation.NewName ?? operation.Name));
        Finish(builder);
    }

    /// <summary>
    /// Writes one ALTER COLUMN statement for each change: the type, the nullability and the default. A change is written when
    /// the operation sets it, so an operation that changes only the default writes only the default.
    /// </summary>
    protected override void Generate(AlterColumnOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        var helper = Dependencies.SqlGenerationHelper;
        var prefix = "ALTER TABLE " + helper.DelimitIdentifier(operation.Table, operation.Schema)
            + " ALTER COLUMN " + helper.DelimitIdentifier(operation.Name);

        var columnType = GetColumnType(operation.Schema, operation.Table, operation.Name, operation, model);
        if (columnType is not null && columnType != operation.OldColumn.ColumnType)
        {
            builder.Append(prefix).Append(" TYPE ").Append(columnType);
            Finish(builder);
        }

        if (operation.IsNullable != operation.OldColumn.IsNullable)
        {
            builder.Append(prefix).Append(operation.IsNullable ? " DROP NOT NULL" : " SET NOT NULL");
            Finish(builder);
        }

        var defaultChanged = !Equals(operation.DefaultValue, operation.OldColumn.DefaultValue)
            || operation.DefaultValueSql != operation.OldColumn.DefaultValueSql;
        if (defaultChanged)
        {
            if (operation.DefaultValue is null && operation.DefaultValueSql is null)
            {
                builder.Append(prefix).Append(" DROP DEFAULT");
            }
            else
            {
                // DefaultValue writes " DEFAULT value", so the statement reads ... SET DEFAULT value.
                builder.Append(prefix).Append(" SET");
                DefaultValue(operation.DefaultValue, operation.DefaultValueSql, columnType ?? string.Empty, builder);
            }

            Finish(builder);
        }
    }

    /// <summary>Ends one statement: its terminator, then the base class's end of statement.</summary>
    private void Finish(MigrationCommandListBuilder builder)
    {
        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        EndStatement(builder);
    }
}
