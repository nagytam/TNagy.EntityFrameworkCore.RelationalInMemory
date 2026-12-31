using System.Data;
using System.Globalization;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>
/// Maps CLR types to the column types of the emulated database. Each value is stored in one of the engine's
/// four storage classes (INTEGER, REAL, TEXT or BLOB), and the type name is the one the dialect uses.
/// </summary>
public sealed class RelationalInMemoryTypeMappingSource : RelationalTypeMappingSource
{
    private readonly RelationalInMemoryCompatibility _compatibility;

    /// <summary>Creates the source for the configured compatibility.</summary>
    public RelationalInMemoryTypeMappingSource(
        TypeMappingSourceDependencies dependencies,
        RelationalTypeMappingSourceDependencies relationalDependencies,
        RelationalInMemoryCompatibility compatibility)
        : base(dependencies, relationalDependencies)
    {
        _compatibility = compatibility;
    }

    /// <inheritdoc />
    protected override RelationalTypeMapping? FindMapping(in RelationalTypeMappingInfo mappingInfo)
    {
        var clrType = mappingInfo.ClrType;
        if (clrType is null)
        {
            return null;
        }

        RelationalTypeMapping Map(StoreKind kind, ValueConverter? converter = null) =>
            new RelationalInMemoryTypeMapping(clrType, Dialect.TypeName(_compatibility, kind), _compatibility, converter);

        // An unsigned type is stored in the next wider signed type, so its largest value fits, as the real providers do.
        if (clrType == typeof(int))
        {
            return new RelationalInMemoryIntTypeMapping(Dialect.TypeName(_compatibility, StoreKind.Int32), _compatibility);
        }

        if (clrType == typeof(ushort))
        {
            return Map(StoreKind.Int32);
        }

        if (clrType == typeof(long) || clrType == typeof(uint))
        {
            return Map(StoreKind.Int64);
        }

        if (clrType == typeof(ulong))
        {
            // Values above long.MaxValue do not fit an INTEGER column, so they are stored as exact text.
            return Map(
                StoreKind.UnsignedInt64,
                new ValueConverter<ulong, string>(
                    v => v.ToString(CultureInfo.InvariantCulture),
                    s => ulong.Parse(s, NumberStyles.None, CultureInfo.InvariantCulture)));
        }

        if (clrType == typeof(short) || clrType == typeof(byte) || clrType == typeof(sbyte))
        {
            return Map(StoreKind.Int16);
        }

        if (clrType == typeof(bool))
        {
            return Map(StoreKind.Boolean, new BoolToZeroOneConverter<long>());
        }

        if (clrType == typeof(double))
        {
            return Map(StoreKind.Double);
        }

        if (clrType == typeof(float))
        {
            return Map(StoreKind.Single);
        }

        if (clrType == typeof(string))
        {
            // HasMaxLength(n) declares a sized column (varchar(n) and so on); without it the column is unbounded.
            return new RelationalInMemoryStringTypeMapping(
                Dialect.TextTypeName(_compatibility, mappingInfo.Size),
                mappingInfo.Size,
                _compatibility);
        }

        if (clrType == typeof(byte[]))
        {
            return Map(StoreKind.Binary);
        }

        if (clrType == typeof(string[]))
        {
            // A text array is stored as a PostgreSQL array literal. PostgreSQL declares it text[]; the other
            // dialects have no array type, so the same literal is stored in their text column.
            var storeType = _compatibility == RelationalInMemoryCompatibility.PostgreSql
                ? "text[]"
                : Dialect.TextTypeName(_compatibility, null);
            // The element mapping marks this as a collection, so EF can still expand a string[] parameter into an IN list.
            var element = FindMapping(new RelationalTypeMappingInfo(typeof(string)));
            return new RelationalInMemoryTypeMapping(clrType, storeType, _compatibility, new StringArrayConverter(), element as RelationalTypeMapping);
        }

        if (clrType == typeof(int[]))
        {
            return PrimitiveArrayMapping(clrType, "integer[]", typeof(int), PrimitiveArrayConverter.Int32(), mappingInfo);
        }

        if (clrType == typeof(long[]))
        {
            return PrimitiveArrayMapping(clrType, "bigint[]", typeof(long), PrimitiveArrayConverter.Int64(), mappingInfo);
        }

        if (clrType == typeof(short[]))
        {
            return PrimitiveArrayMapping(clrType, "smallint[]", typeof(short), PrimitiveArrayConverter.Int16(), mappingInfo);
        }

        if (clrType == typeof(double[]))
        {
            return PrimitiveArrayMapping(clrType, "double precision[]", typeof(double), PrimitiveArrayConverter.Double(), mappingInfo);
        }

        if (clrType == typeof(decimal))
        {
            // HasPrecision(p, s) declares the column's precision and scale; without it the default is (18, 2).
            return new RelationalInMemoryTypeMapping(
                clrType,
                Dialect.DecimalTypeName(_compatibility, mappingInfo.Precision, mappingInfo.Scale),
                _compatibility,
                new ValueConverter<decimal, string>(
                    v => v.ToString(CultureInfo.InvariantCulture),
                    s => decimal.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture)));
        }

        if (clrType == typeof(DateTime))
        {
            return Map(StoreKind.DateTime, new DateTimeToStringConverter());
        }

        if (clrType == typeof(Guid))
        {
            return Map(StoreKind.Guid, new GuidToStringConverter());
        }

        if (clrType == typeof(TimeSpan))
        {
            return Map(StoreKind.Time, new TimeSpanToStringConverter());
        }

        if (clrType == typeof(DateTimeOffset))
        {
            // The round-trip "O" format keeps the offset and the full tick precision, and sorts as text.
            return Map(
                StoreKind.DateTimeOffset,
                new ValueConverter<DateTimeOffset, string>(
                    v => v.ToString("O", CultureInfo.InvariantCulture),
                    s => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }

        if (clrType == typeof(DateOnly))
        {
            return Map(
                StoreKind.Date,
                new ValueConverter<DateOnly, string>(
                    v => v.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    s => DateOnly.ParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture)));
        }

        if (clrType == typeof(TimeOnly))
        {
            return Map(
                StoreKind.TimeOfDay,
                new ValueConverter<TimeOnly, string>(
                    v => v.ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture),
                    s => TimeOnly.ParseExact(s, "HH:mm:ss.fffffff", CultureInfo.InvariantCulture)));
        }

        if (clrType == typeof(char))
        {
            return Map(
                StoreKind.Text,
                new ValueConverter<char, string>(
                    v => v.ToString(),
                    s => s[0]));
        }

        return null;
    }

    /// <summary>
    /// A numeric array is stored as its PostgreSQL array literal. PostgreSQL declares the typed array; the other dialects
    /// have no array type, so the same literal is stored in their text column.
    /// </summary>
    private RelationalTypeMapping PrimitiveArrayMapping(
        Type clrType,
        string postgreSqlStoreType,
        Type elementType,
        ValueConverter converter,
        in RelationalTypeMappingInfo mappingInfo)
    {
        var storeType = _compatibility == RelationalInMemoryCompatibility.PostgreSql
            ? postgreSqlStoreType
            : Dialect.TextTypeName(_compatibility, null);
        var element = FindMapping(new RelationalTypeMappingInfo(elementType)) as RelationalTypeMapping;
        return new RelationalInMemoryTypeMapping(clrType, storeType, _compatibility, converter, element);
    }

    /// <summary>
    /// The mapping of a collection, such as the List&lt;Guid&gt; of an IN clause: the collection's CLR type, with the
    /// element's mapping as <see cref="CoreTypeMapping.ElementTypeMapping"/>. EF expands the parameter per element.
    /// </summary>
    // FindCollectionMapping is EF's internal extension point for collection parameters (the IN clause). It is the only
    // place to supply the element mapping, so the override stays; EF marks the API internal, not removed.
#pragma warning disable EF1001
    protected override RelationalTypeMapping? FindCollectionMapping(
        RelationalTypeMappingInfo info,
        Type modelType,
        Type? providerType,
        CoreTypeMapping? elementMapping)
    {
        if (elementMapping is RelationalTypeMapping element && modelType != typeof(string) && modelType != typeof(byte[]))
        {
            return new RelationalInMemoryTypeMapping(modelType, element.StoreType, _compatibility, elementMapping: element);
        }

        return base.FindCollectionMapping(info, modelType, providerType, elementMapping);
    }
#pragma warning restore EF1001
}

/// <summary>
/// The mapping of <c>string</c>. It derives from EF Core's <see cref="StringTypeMapping"/>, which the query translator
/// needs to translate <c>Contains</c>, <c>StartsWith</c> and <c>EndsWith</c> to LIKE, and it carries the declared size.
/// </summary>
public sealed class RelationalInMemoryStringTypeMapping : StringTypeMapping
{
    private readonly RelationalInMemoryCompatibility _compatibility;

    /// <summary>Creates the mapping for a text column with the dialect's type name and an optional declared size.</summary>
    public RelationalInMemoryStringTypeMapping(string storeType, int? size, RelationalInMemoryCompatibility compatibility)
        : base(storeType, System.Data.DbType.String, unicode: true, size)
    {
        _compatibility = compatibility;
    }

    private RelationalInMemoryStringTypeMapping(RelationalTypeMappingParameters parameters, RelationalInMemoryCompatibility compatibility)
        : base(parameters)
    {
        _compatibility = compatibility;
    }

    /// <inheritdoc />
    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters) =>
        new RelationalInMemoryStringTypeMapping(parameters, _compatibility);
}

/// <summary>The mapping of one CLR type to one column type of the emulated dialect.</summary>
public sealed class RelationalInMemoryTypeMapping : RelationalTypeMapping
{
    private readonly RelationalInMemoryCompatibility _compatibility;
    private readonly CoreTypeMapping? _elementMapping;

    /// <summary>Creates a mapping.</summary>
    public RelationalInMemoryTypeMapping(
        Type clrType,
        string storeType,
        RelationalInMemoryCompatibility compatibility,
        ValueConverter? converter = null,
        CoreTypeMapping? elementMapping = null)
        : base(new RelationalTypeMappingParameters(
            new CoreTypeMappingParameters(clrType, converter),
            storeType,
            StoreTypePostfix.None))
    {
        _compatibility = compatibility;
        _elementMapping = elementMapping;
    }

    private RelationalInMemoryTypeMapping(RelationalTypeMappingParameters parameters, RelationalInMemoryCompatibility compatibility, CoreTypeMapping? elementMapping)
        : base(parameters)
    {
        _compatibility = compatibility;
        _elementMapping = elementMapping;
    }

    /// <inheritdoc />
    public override CoreTypeMapping? ElementTypeMapping => _elementMapping;

    /// <summary>The compatibility the mapping was created for.</summary>
    public RelationalInMemoryCompatibility Compatibility => _compatibility;

    /// <inheritdoc />
    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters) =>
        new RelationalInMemoryTypeMapping(parameters, _compatibility, _elementMapping);

    /// <summary>Writes a value as an SQL literal of the dialect: quoted text, hex binary, numbers and TRUE/FALSE or 1/0.</summary>
    protected override string GenerateNonNullSqlLiteral(object value) => value switch
    {
        string text => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'",
        byte[] bytes => "X'" + Convert.ToHexString(bytes) + "'",
        bool flag => Dialect.BooleanLiteral(_compatibility, flag),
        double number => number.ToString("R", CultureInfo.InvariantCulture),
        float number => number.ToString("R", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)
            ?? throw new InvalidOperationException($"No SQL literal for a value of type {value.GetType()}."),
    };
}
