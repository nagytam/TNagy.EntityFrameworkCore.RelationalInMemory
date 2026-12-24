namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>ORDER BY comparison shared by SELECT, compound queries and window functions.</summary>
internal static class SqlOrdering
{
    /// <summary>
    /// Sorts stably by the ORDER BY terms. Each term's key is read by <paramref name="keys"/>. Within a term, NULL sorts
    /// first when the term says NULLS FIRST, or when the dialect puts NULL lowest and the term does not say otherwise; a
    /// descending term reverses the order of the values, not the placement of NULL.
    /// </summary>
    public static List<T> SortRows<T>(List<T> items, Func<T, object?[]> keys, IReadOnlyList<OrderItem> order, bool?[] ignoreCase)
    {
        var nullIsLowest = Dialect.NullsSortFirst(DialectScope.Current);
        var nullsAlwaysLast = Dialect.NullsAlwaysLast(DialectScope.Current);
        var indexed = items.Select((item, index) => (Item: item, Index: index)).ToList();
        indexed.Sort((x, y) =>
        {
            var left = keys(x.Item);
            var right = keys(y.Item);
            for (var k = 0; k < order.Count; k++)
            {
                var c = CompareKey(left[k], right[k], order[k], ignoreCase[k], nullIsLowest, nullsAlwaysLast);
                if (c != 0)
                {
                    return c;
                }
            }

            return x.Index.CompareTo(y.Index);
        });
        return indexed.Select(x => x.Item).ToList();
    }

    private static int CompareKey(object? a, object? b, OrderItem term, bool? ignoreCase, bool nullIsLowest, bool nullsAlwaysLast)
    {
        if (a is null || b is null)
        {
            if (a is null && b is null)
            {
                return 0;
            }

            var nullsFirst = term.NullsFirst ?? (!nullsAlwaysLast && nullIsLowest != term.Descending);
            return (a is null) == nullsFirst ? -1 : 1;
        }

        var c = SqlValue.Compare(a, b, ignoreCase);
        return term.Descending ? -c : c;
    }
}
