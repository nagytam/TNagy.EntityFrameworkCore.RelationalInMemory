using System.Data;
using System.Data.Common;
using System.Globalization;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Data;

/// <summary>Reads the rows of a query result.</summary>
public sealed class RelationalInMemoryDataReader : DbDataReader
{
    private readonly long _rowsAffected;
    private readonly Queue<QueryResult> _following;
    private readonly Dictionary<string, int> _ordinals = new(StringComparer.OrdinalIgnoreCase);
    private QueryResult _result;
    private int _position = -1;
    private bool _closed;

    internal RelationalInMemoryDataReader(QueryResult result)
    {
        _rowsAffected = result.RowsAffected;
        _following = new Queue<QueryResult>(result.Following ?? []);
        _result = result;
        MapOrdinals();
    }

    private void MapOrdinals()
    {
        var result = _result;
        _ordinals.Clear();
        for (var i = 0; i < result.Columns.Length; i++)
        {
            _ordinals.TryAdd(result.Columns[i], i);
        }
    }

    /// <inheritdoc />
    public override int Depth => 0;

    /// <inheritdoc />
    public override int FieldCount => _result.Columns.Length;

    /// <inheritdoc />
    public override bool HasRows => _result.Rows.Count > 0;

    /// <inheritdoc />
    public override bool IsClosed => _closed;

    /// <inheritdoc />
    public override int RecordsAffected => (int)Math.Min(_rowsAffected, int.MaxValue);

    /// <inheritdoc />
    public override object this[int ordinal] => GetValue(ordinal);

    /// <inheritdoc />
    public override object this[string name] => GetValue(GetOrdinal(name));

    /// <inheritdoc />
    public override bool Read()
    {
        if (_closed)
        {
            return false;
        }

        _position++;
        return _position < _result.Rows.Count;
    }

    /// <inheritdoc />
    public override bool NextResult()
    {
        if (_closed || !_following.TryDequeue(out var next))
        {
            // As ADO.NET providers do, moving past the last result set leaves no rows to read.
            _position = _result.Rows.Count;
            return false;
        }

        _result = next;
        _position = -1;
        MapOrdinals();
        return true;
    }

    /// <inheritdoc />
    public override void Close() => _closed = true;

    private object?[] CurrentRow()
    {
        if (_position < 0 || _position >= _result.Rows.Count)
        {
            throw new InvalidOperationException("No current row.");
        }

        return _result.Rows[_position];
    }

    /// <inheritdoc />
    public override bool IsDBNull(int ordinal) => CurrentRow()[ordinal] is null;

    /// <inheritdoc />
    public override object GetValue(int ordinal) => Detach(CurrentRow()[ordinal]) ?? DBNull.Value;

    /// <inheritdoc />
    public override int GetValues(object[] values)
    {
        var row = CurrentRow();
        var count = Math.Min(values.Length, row.Length);
        for (var i = 0; i < count; i++)
        {
            values[i] = Detach(row[i]) ?? DBNull.Value;
        }

        return count;
    }

    /// <inheritdoc />
    public override int GetOrdinal(string name) =>
        _ordinals.TryGetValue(name, out var ordinal)
            ? ordinal
            : throw new IndexOutOfRangeException($"No column named '{name}'.");

    /// <inheritdoc />
    public override string GetName(int ordinal) => _result.Columns[ordinal];

    /// <summary>
    /// The value that describes a column's type: the current row's value, or before the first row (as a buffering reader asks
    /// for metadata up front) the first non-null value of the column.
    /// </summary>
    private object? TypeSample(int ordinal)
    {
        if (_position >= 0 && _position < _result.Rows.Count)
        {
            return _result.Rows[_position][ordinal];
        }

        foreach (var row in _result.Rows)
        {
            if (row[ordinal] is { } value)
            {
                return value;
            }
        }

        return null;
    }

    /// <inheritdoc />
    public override string GetDataTypeName(int ordinal) => TypeSample(ordinal) switch
    {
        long => "INTEGER",
        double => "REAL",
        string => "TEXT",
        byte[] => "BLOB",
        _ => "NULL",
    };

    /// <inheritdoc />
    public override Type GetFieldType(int ordinal) => TypeSample(ordinal) switch
    {
        long => typeof(long),
        double => typeof(double),
        string => typeof(string),
        byte[] => typeof(byte[]),
        _ => typeof(object),
    };

    /// <inheritdoc />
    public override bool GetBoolean(int ordinal) => Convert.ToInt64(GetRequired(ordinal), CultureInfo.InvariantCulture) != 0;

    /// <inheritdoc />
    public override byte GetByte(int ordinal) => (byte)GetInt64(ordinal);

    /// <inheritdoc />
    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
    {
        var bytes = (byte[])GetRequired(ordinal);
        if (buffer is null)
        {
            return bytes.Length;
        }

        var count = (int)Math.Min(length, bytes.Length - dataOffset);
        Array.Copy(bytes, dataOffset, buffer, bufferOffset, count);
        return count;
    }

    /// <inheritdoc />
    public override char GetChar(int ordinal) => GetString(ordinal)[0];

    /// <inheritdoc />
    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length)
    {
        var text = GetString(ordinal);
        if (buffer is null)
        {
            return text.Length;
        }

        var count = (int)Math.Min(length, text.Length - dataOffset);
        text.CopyTo((int)dataOffset, buffer, bufferOffset, count);
        return count;
    }

    /// <inheritdoc />
    public override DateTime GetDateTime(int ordinal) =>
        DateTime.Parse(GetString(ordinal), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    /// <inheritdoc />
    public override decimal GetDecimal(int ordinal) =>
        decimal.Parse(GetString(ordinal), NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <inheritdoc />
    public override double GetDouble(int ordinal) => Convert.ToDouble(GetRequired(ordinal), CultureInfo.InvariantCulture);

    /// <inheritdoc />
    public override float GetFloat(int ordinal) => (float)GetDouble(ordinal);

    /// <inheritdoc />
    public override Guid GetGuid(int ordinal) => Guid.Parse(GetString(ordinal));

    /// <inheritdoc />
    public override short GetInt16(int ordinal) => (short)GetInt64(ordinal);

    /// <inheritdoc />
    public override int GetInt32(int ordinal) => (int)GetInt64(ordinal);

    /// <inheritdoc />
    public override long GetInt64(int ordinal) => Convert.ToInt64(GetRequired(ordinal), CultureInfo.InvariantCulture);

    /// <inheritdoc />
    public override string GetString(int ordinal) => GetRequired(ordinal) switch
    {
        string s => s,
        byte[] bytes => Convert.ToHexString(bytes),
        var other => Convert.ToString(other, CultureInfo.InvariantCulture)!,
    };

    /// <inheritdoc />
    public override T GetFieldValue<T>(int ordinal)
    {
        var value = GetRequired(ordinal);
        var type = typeof(T);
        if (type == typeof(bool))
        {
            return (T)(object)(Convert.ToInt64(value, CultureInfo.InvariantCulture) != 0);
        }

        if (type == typeof(int))
        {
            return (T)(object)(int)Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }

        if (type == typeof(long))
        {
            return (T)(object)Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }

        if (type == typeof(double))
        {
            return (T)(object)Convert.ToDouble(value, CultureInfo.InvariantCulture);
        }

        if (type == typeof(string))
        {
            return (T)(object)GetString(ordinal);
        }

        if (type == typeof(decimal))
        {
            return (T)(object)GetDecimal(ordinal);
        }

        if (type == typeof(DateTime))
        {
            return (T)(object)GetDateTime(ordinal);
        }

        if (type == typeof(Guid))
        {
            return (T)(object)GetGuid(ordinal);
        }

        if (type == typeof(char))
        {
            return (T)(object)GetString(ordinal)[0];
        }

        // Narrower and unsigned integers and float: the stored value is a long or a double.
        if (type.IsPrimitive && value is not null)
        {
            return (T)Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
        }

        // A NULL stored value reaches here only for a nullable or reference type, where T itself allows null.
        return (T)Detach(value)!;
    }

    /// <inheritdoc />
    public override System.Collections.IEnumerator GetEnumerator()
    {
        for (var i = 0; i < FieldCount; i++)
        {
            yield return GetValue(i);
        }
    }

    private object GetRequired(int ordinal)
    {
        var value = CurrentRow()[ordinal];
        return value ?? throw new InvalidCastException("The column value is NULL.");
    }

    // Hands out a copy of a binary value. The row keeps its own array, so a caller that changes the
    // array it received (a value converter that works in place, for example) must not change the stored
    // value that a later read returns. Real providers return a new array on every read, and so does this one.
    private static object? Detach(object? value) => value is byte[] bytes ? bytes.Clone() : value;
}
