using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
/// Set-based inserts, updates and deletes that write many entities with few statements.
/// </summary>
/// <remarks>
/// <para>
/// Each statement carries up to <see cref="MaxParametersPerStatement"/> parameters. Rows are grouped into chunks that fit that limit.
/// All chunks run in one transaction: the current transaction if the context has one, otherwise a new one that is committed on success.
/// </para>
/// <para>
/// These methods write straight to the database. They do not run change tracking, interceptors or <c>SaveChanges</c>, and the
/// entities are not attached to the context afterwards. Entities with a database-generated key that is left at its default are
/// inserted without that column, and the generated key is not written back to the entity.
/// </para>
/// </remarks>
public static class RelationalInMemoryBulkExtensions
{
    /// <summary>The most parameters one generated statement uses.</summary>
    public const int MaxParametersPerStatement = 900;

    /// <summary>
    /// The most rows one statement matches with <c>OR</c>-combined key conditions. The engine evaluates such a chain recursively,
    /// so long chains are split. A single-column key matches with a flat <c>IN</c> list and is not limited this way.
    /// </summary>
    private const int MaxRowsPerOrStatement = 100;

    /// <summary>
    /// Inserts every entity with one multi-row <c>INSERT</c> per chunk. Returns the number of rows inserted.
    /// </summary>
    public static int BulkInsert<TEntity>(this DbContext context, IEnumerable<TEntity> entities)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entities);

        var target = Target.For<TEntity>(context);
        var rows = entities.Select(entity => target.InsertRow(entity)).ToList();
        if (rows.Count == 0)
        {
            return 0;
        }

        return Run(context, command =>
        {
            var inserted = 0;
            // Rows that include the same columns share a statement shape, so group them by their column list.
            foreach (var group in rows.GroupBy(row => row.Columns, ColumnsComparer.Instance))
            {
                var columns = group.Key;
                var perRow = columns.Count;
                foreach (var chunk in group.Chunk(Math.Max(1, MaxParametersPerStatement / perRow)))
                {
                    command.Parameters.Clear();
                    var sql = new System.Text.StringBuilder();
                    sql.Append("INSERT INTO ").Append(target.Table).Append(" (")
                        .Append(string.Join(", ", columns.Select(c => c.Quoted))).Append(") VALUES ");
                    var values = new List<string>();
                    foreach (var row in chunk)
                    {
                        var placeholders = new List<string>();
                        foreach (var value in row.Values)
                        {
                            placeholders.Add(AddParameter(command, value));
                        }

                        values.Add("(" + string.Join(", ", placeholders) + ")");
                    }

                    sql.Append(string.Join(", ", values));
                    command.CommandText = sql.ToString();
                    inserted += command.ExecuteNonQuery();
                }
            }

            return inserted;
        });
    }

    /// <summary>
    /// Updates the non-key columns of every entity, matching each row by its primary key. Returns the number of rows updated.
    /// </summary>
    /// <remarks>Each statement is an <c>UPDATE</c> with a <c>CASE</c> expression per column that picks the new value for each key.</remarks>
    public static int BulkUpdate<TEntity>(this DbContext context, IEnumerable<TEntity> entities)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entities);

        var target = Target.For<TEntity>(context);
        if (target.SetColumns.Count == 0)
        {
            throw new InvalidOperationException($"BulkUpdate has no non-key columns to update on {typeof(TEntity).Name}.");
        }

        var rows = entities.Select(entity => target.KeyedRow(entity)).ToList();
        if (rows.Count == 0)
        {
            return 0;
        }

        // Per row: one key match per column in each CASE, one value per column, plus the WHERE key match.
        var keys = target.KeyColumns.Count;
        var cols = target.SetColumns.Count;
        var perRow = cols * keys + cols + keys;
        var perChunk = RowsPerChunk(perRow, keys);

        return Run(context, command =>
        {
            var updated = 0;
            foreach (var chunk in rows.Chunk(perChunk))
            {
                command.Parameters.Clear();
                var sql = new System.Text.StringBuilder("UPDATE ").Append(target.Table).Append(" SET ");
                var assignments = new List<string>();
                for (var c = 0; c < cols; c++)
                {
                    var column = target.SetColumns[c];
                    var branches = new List<string>();
                    foreach (var row in chunk)
                    {
                        var when = KeyMatch(command, target.KeyColumns, row.Keys);
                        var then = AddParameter(command, row.Values[c]);
                        branches.Add($"WHEN {when} THEN {then}");
                    }

                    assignments.Add($"{column.Quoted} = CASE {string.Join(" ", branches)} ELSE {column.Quoted} END");
                }

                sql.Append(string.Join(", ", assignments)).Append(" WHERE ");
                sql.Append(KeyFilter(command, target.KeyColumns, chunk));
                command.CommandText = sql.ToString();
                updated += command.ExecuteNonQuery();
            }

            return updated;
        });
    }

    /// <summary>
    /// Deletes every entity, matching each row by its primary key. Returns the number of rows deleted.
    /// </summary>
    public static int BulkDelete<TEntity>(this DbContext context, IEnumerable<TEntity> entities)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entities);

        var target = Target.For<TEntity>(context);
        var rows = entities.Select(entity => target.KeyedRow(entity)).ToList();
        if (rows.Count == 0)
        {
            return 0;
        }

        var perChunk = RowsPerChunk(target.KeyColumns.Count, target.KeyColumns.Count);

        return Run(context, command =>
        {
            var deleted = 0;
            foreach (var chunk in rows.Chunk(perChunk))
            {
                command.Parameters.Clear();
                command.CommandText = $"DELETE FROM {target.Table} WHERE {KeyFilter(command, target.KeyColumns, chunk)}";
                deleted += command.ExecuteNonQuery();
            }

            return deleted;
        });
    }

    /// <summary>Runs <paramref name="work"/> on one command inside a transaction, opening the connection if it is closed.</summary>
    private static int Run(DbContext context, Func<DbCommand, int> work)
    {
        var database = context.Database;
        var connection = database.GetDbConnection();
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere)
        {
            connection.Open();
        }

        try
        {
            var ownsTransaction = database.CurrentTransaction is null;
            var transaction = ownsTransaction ? database.BeginTransaction() : database.CurrentTransaction!;
            try
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction.GetDbTransaction();
                var result = work(command);
                if (ownsTransaction)
                {
                    transaction.Commit();
                }

                return result;
            }
            finally
            {
                if (ownsTransaction)
                {
                    transaction.Dispose();
                }
            }
        }
        finally
        {
            if (openedHere)
            {
                connection.Close();
            }
        }
    }

    private static string AddParameter(DbCommand command, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@p" + command.Parameters.Count;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
        return parameter.ParameterName;
    }

    private static int RowsPerChunk(int parametersPerRow, int keyCount)
    {
        var byParameters = Math.Max(1, MaxParametersPerStatement / parametersPerRow);
        return keyCount == 1 ? byParameters : Math.Min(byParameters, MaxRowsPerOrStatement);
    }

    /// <summary>Matches the rows of one chunk: a flat <c>IN</c> list for a single-column key, otherwise <c>OR</c> of key matches.</summary>
    private static string KeyFilter(DbCommand command, IReadOnlyList<Column> keys, IReadOnlyList<KeyedRow> chunk)
    {
        if (keys.Count == 1)
        {
            var values = chunk.Select(row => AddParameter(command, row.Keys[0]));
            return $"{keys[0].Quoted} IN ({string.Join(", ", values)})";
        }

        return string.Join(" OR ", chunk.Select(row => KeyMatch(command, keys, row.Keys)));
    }

    private static string KeyMatch(DbCommand command, IReadOnlyList<Column> keys, IReadOnlyList<object?> values)
    {
        var parts = new List<string>();
        for (var i = 0; i < keys.Count; i++)
        {
            parts.Add($"{keys[i].Quoted} = {AddParameter(command, values[i])}");
        }

        return "(" + string.Join(" AND ", parts) + ")";
    }

    /// <summary>A column of the target table, with its identifier already quoted.</summary>
    private sealed class Column(IProperty property, string name, string quoted, RelationalTypeMapping? mapping)
    {
        public IProperty Property { get; } = property;
        public string Name { get; } = name;
        public string Quoted { get; } = quoted;
        public RelationalTypeMapping? Mapping { get; } = mapping;

        public object? ToProvider(object? clrValue) =>
            Mapping?.Converter is { } converter ? converter.ConvertToProvider(clrValue) : clrValue;
    }

    private sealed record InsertRow(IReadOnlyList<Column> Columns, IReadOnlyList<object?> Values);

    private sealed record KeyedRow(IReadOnlyList<object?> Keys, IReadOnlyList<object?> Values);

    /// <summary>Compares two column lists by their column names, so rows of the same shape share a statement.</summary>
    private sealed class ColumnsComparer : IEqualityComparer<IReadOnlyList<Column>>
    {
        public static readonly ColumnsComparer Instance = new();

        public bool Equals(IReadOnlyList<Column>? x, IReadOnlyList<Column>? y) =>
            x is not null && y is not null && x.Select(c => c.Name).SequenceEqual(y.Select(c => c.Name));

        public int GetHashCode(IReadOnlyList<Column> obj) => string.Join("\u001f", obj.Select(c => c.Name)).GetHashCode();
    }

    /// <summary>The mapped table of one entity type, with its columns resolved once per call.</summary>
    private sealed class Target
    {
        private Target(string table, IReadOnlyList<Column> keyColumns, IReadOnlyList<Column> setColumns, IReadOnlyList<Column> allColumns)
        {
            Table = table;
            KeyColumns = keyColumns;
            SetColumns = setColumns;
            AllColumns = allColumns;
        }

        public string Table { get; }
        public IReadOnlyList<Column> KeyColumns { get; }
        public IReadOnlyList<Column> SetColumns { get; }
        public IReadOnlyList<Column> AllColumns { get; }

        public static Target For<TEntity>(DbContext context) where TEntity : class
        {
            var entityType = context.Model.FindEntityType(typeof(TEntity))
                ?? throw new InvalidOperationException($"{typeof(TEntity).Name} is not an entity type in this model.");
            if (entityType.BaseType is not null || entityType.GetDirectlyDerivedTypes().Any())
            {
                throw new NotSupportedException($"Bulk operations do not support inheritance mappings: {typeof(TEntity).Name}.");
            }

            if (entityType.IsOwned())
            {
                throw new NotSupportedException($"Bulk operations do not support owned types: {typeof(TEntity).Name}.");
            }

            var tableName = entityType.GetTableName()
                ?? throw new InvalidOperationException($"{typeof(TEntity).Name} is not mapped to a table.");
            var schema = entityType.GetSchema();
            var storeObject = StoreObjectIdentifier.Table(tableName, schema);
            var helper = context.GetService<ISqlGenerationHelper>();
            var mappingSource = context.GetService<IRelationalTypeMappingSource>();

            var key = entityType.FindPrimaryKey()
                ?? throw new InvalidOperationException($"{typeof(TEntity).Name} needs a primary key for bulk update and delete.");

            var all = new List<Column>();
            foreach (var property in entityType.GetProperties())
            {
                var columnName = property.GetColumnName(storeObject);
                if (columnName is null)
                {
                    continue;
                }

                all.Add(new Column(property, columnName, helper.DelimitIdentifier(columnName), mappingSource.FindMapping(property)));
            }

            var keyNames = key.Properties.Select(p => p.Name).ToHashSet();
            var keyColumns = all.Where(c => keyNames.Contains(c.Property.Name)).ToList();
            var setColumns = all.Where(c => !keyNames.Contains(c.Property.Name)).ToList();

            return new Target(helper.DelimitIdentifier(tableName, schema), keyColumns, setColumns, all);
        }

        /// <summary>The values for an INSERT, leaving out generated keys that have no value.</summary>
        public InsertRow InsertRow(object entity)
        {
            var columns = new List<Column>();
            var values = new List<object?>();
            foreach (var column in AllColumns)
            {
                var clr = column.Property.GetGetter().GetClrValue(entity);
                if (column.Property.ValueGenerated.HasFlag(ValueGenerated.OnAdd) && IsDefault(clr, column.Property.ClrType))
                {
                    continue;
                }

                columns.Add(column);
                values.Add(column.ToProvider(clr));
            }

            if (columns.Count == 0)
            {
                throw new InvalidOperationException($"{Table} has no column to insert.");
            }

            return new InsertRow(columns, values);
        }

        /// <summary>The key values and the non-key values for an UPDATE or DELETE.</summary>
        public KeyedRow KeyedRow(object entity)
        {
            var keys = KeyColumns.Select(c => c.ToProvider(c.Property.GetGetter().GetClrValue(entity))).ToList();
            var values = SetColumns.Select(c => c.ToProvider(c.Property.GetGetter().GetClrValue(entity))).ToList();
            return new KeyedRow(keys, values);
        }

        private static bool IsDefault(object? value, Type clrType)
        {
            if (value is null)
            {
                return true;
            }

            var underlying = Nullable.GetUnderlyingType(clrType) ?? clrType;
            return underlying.IsValueType && value.Equals(Activator.CreateInstance(underlying));
        }
    }
}
