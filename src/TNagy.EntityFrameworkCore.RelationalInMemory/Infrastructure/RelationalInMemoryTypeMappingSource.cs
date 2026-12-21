using System.Globalization;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>Maps CLR types to the four storage classes of the engine: INTEGER, REAL, TEXT and BLOB.</summary>
public sealed class RelationalInMemoryTypeMappingSource : RelationalTypeMappingSource
{
    /// <summary>Creates the source.</summary>
    public RelationalInMemoryTypeMappingSource(
        TypeMappingSourceDependencies dependencies,
        RelationalTypeMappingSourceDependencies relationalDependencies)
        : base(dependencies, relationalDependencies)
    {
    }

    /// <inheritdoc />
    protected override RelationalTypeMapping? FindMapping(in RelationalTypeMappingInfo mappingInfo)
    {
        var clrType = mappingInfo.ClrType;
        if (clrType is null)
        {
            return null;
        }

        if (clrType == typeof(int) || clrType == typeof(long) || clrType == typeof(short)
            || clrType == typeof(byte) || clrType == typeof(sbyte) || clrType == typeof(ushort)
            || clrType == typeof(uint))
        {
            return new RelationalInMemoryTypeMapping(clrType, "INTEGER");
        }

        if (clrType == typeof(bool))
        {
            return new RelationalInMemoryTypeMapping(
                clrType, "INTEGER", new BoolToZeroOneConverter<long>());
        }

        if (clrType == typeof(double) || clrType == typeof(float))
        {
            return new RelationalInMemoryTypeMapping(clrType, "REAL");
        }

        if (clrType == typeof(string))
        {
            return new RelationalInMemoryTypeMapping(clrType, "TEXT");
        }

        if (clrType == typeof(byte[]))
        {
            return new RelationalInMemoryTypeMapping(clrType, "BLOB");
        }

        if (clrType == typeof(decimal))
        {
            return new RelationalInMemoryTypeMapping(
                clrType,
                "TEXT",
                new ValueConverter<decimal, string>(
                    v => v.ToString(CultureInfo.InvariantCulture),
                    s => decimal.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture)));
        }

        if (clrType == typeof(DateTime))
        {
            return new RelationalInMemoryTypeMapping(clrType, "TEXT", new DateTimeToStringConverter());
        }

        if (clrType == typeof(Guid))
        {
            return new RelationalInMemoryTypeMapping(clrType, "TEXT", new GuidToStringConverter());
        }

        if (clrType == typeof(TimeSpan))
        {
            return new RelationalInMemoryTypeMapping(clrType, "TEXT", new TimeSpanToStringConverter());
        }

        return null;
    }
}

/// <summary>The mapping of one CLR type to one storage class.</summary>
public sealed class RelationalInMemoryTypeMapping : RelationalTypeMapping
{
    /// <summary>Creates a mapping.</summary>
    public RelationalInMemoryTypeMapping(Type clrType, string storeType, ValueConverter? converter = null)
        : base(new RelationalTypeMappingParameters(
            new CoreTypeMappingParameters(clrType, converter),
            storeType,
            StoreTypePostfix.None))
    {
    }

    private RelationalInMemoryTypeMapping(RelationalTypeMappingParameters parameters)
        : base(parameters)
    {
    }

    /// <inheritdoc />
    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters) =>
        new RelationalInMemoryTypeMapping(parameters);

    /// <summary>Writes a value as an SQL literal the engine reads: quoted text, hex blobs, numbers and 0/1 for booleans.</summary>
    protected override string GenerateNonNullSqlLiteral(object value) => value switch
    {
        string text => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'",
        byte[] bytes => "X'" + Convert.ToHexString(bytes) + "'",
        bool flag => flag ? "1" : "0",
        double number => number.ToString("R", CultureInfo.InvariantCulture),
        float number => number.ToString("R", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)
            ?? throw new InvalidOperationException($"No SQL literal for a value of type {value.GetType()}."),
    };
}
