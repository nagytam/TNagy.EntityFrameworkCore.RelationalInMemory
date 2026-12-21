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

        if (clrType == typeof(int) || clrType == typeof(uint))
        {
            return Map(StoreKind.Int32);
        }

        if (clrType == typeof(long) || clrType == typeof(ulong))
        {
            return Map(StoreKind.Int64);
        }

        if (clrType == typeof(short) || clrType == typeof(ushort) || clrType == typeof(byte) || clrType == typeof(sbyte))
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
            return Map(StoreKind.Text);
        }

        if (clrType == typeof(byte[]))
        {
            return Map(StoreKind.Binary);
        }

        if (clrType == typeof(decimal))
        {
            return Map(
                StoreKind.Decimal,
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

        return null;
    }
}

/// <summary>The mapping of one CLR type to one column type of the emulated dialect.</summary>
public sealed class RelationalInMemoryTypeMapping : RelationalTypeMapping
{
    private readonly RelationalInMemoryCompatibility _compatibility;

    /// <summary>Creates a mapping.</summary>
    public RelationalInMemoryTypeMapping(
        Type clrType,
        string storeType,
        RelationalInMemoryCompatibility compatibility,
        ValueConverter? converter = null)
        : base(new RelationalTypeMappingParameters(
            new CoreTypeMappingParameters(clrType, converter),
            storeType,
            StoreTypePostfix.None))
    {
        _compatibility = compatibility;
    }

    private RelationalInMemoryTypeMapping(RelationalTypeMappingParameters parameters, RelationalInMemoryCompatibility compatibility)
        : base(parameters)
    {
        _compatibility = compatibility;
    }

    /// <inheritdoc />
    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters) =>
        new RelationalInMemoryTypeMapping(parameters, _compatibility);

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
