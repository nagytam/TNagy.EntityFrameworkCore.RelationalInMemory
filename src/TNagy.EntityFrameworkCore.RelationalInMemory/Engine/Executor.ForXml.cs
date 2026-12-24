using System.Globalization;
using System.Text;
using System.Xml;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>SQL Server's FOR XML RAW, AUTO and PATH.</summary>
internal sealed partial class Executor
{
    private const string XsiNamespace = "http://www.w3.org/2001/XMLSchema-instance";

    private sealed class XmlNodeBuilder(string name)
    {
        public string Name { get; } = name;

        public List<(string Name, string Value)> Attributes { get; } = [];

        /// <summary>Child elements (<see cref="XmlNodeBuilder"/>) and markup or escaped text (string).</summary>
        public List<object> Content { get; } = [];

        /// <summary>The last child when it has the name, else a new one: adjacent columns share their parent elements.</summary>
        public XmlNodeBuilder Child(string child)
        {
            if (Content.Count > 0 && Content[^1] is XmlNodeBuilder last && last.Name == child)
            {
                return last;
            }

            var added = new XmlNodeBuilder(child);
            Content.Add(added);
            return added;
        }

        public void Attribute(string attribute, string value)
        {
            if (Content.Count > 0)
            {
                throw XmlError($"The attribute {attribute} must not come after element content.");
            }

            if (Attributes.Any(a => a.Name == attribute))
            {
                throw XmlError($"The attribute {attribute} appears twice in one element.");
            }

            Attributes.Add((attribute, value));
        }

        public void Write(StringBuilder to)
        {
            // An element with no name only holds the content of one row of PATH('').
            if (Name.Length > 0)
            {
                to.Append('<').Append(Name);
                foreach (var (attribute, value) in Attributes)
                {
                    to.Append(' ').Append(attribute).Append("=\"").Append(Escape(value, attribute: true)).Append('"');
                }

                if (Content.Count == 0)
                {
                    to.Append("/>");
                    return;
                }

                to.Append('>');
            }

            foreach (var item in Content)
            {
                if (item is XmlNodeBuilder child)
                {
                    child.Write(to);
                }
                else
                {
                    to.Append((string)item);
                }
            }

            if (Name.Length > 0)
            {
                to.Append("</").Append(Name).Append('>');
            }
        }
    }

    private static RelationalInMemoryException XmlError(string message) =>
        new(RelationalInMemoryErrorCode.InvalidValue, "FOR XML: " + message);

    private static string Escape(string text, bool attribute)
    {
        var escaped = text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal).Replace("\r", "&#x0D;", StringComparison.Ordinal);
        return attribute
            ? escaped.Replace("\"", "&quot;", StringComparison.Ordinal).Replace("\n", "&#x0A;", StringComparison.Ordinal).Replace("\t", "&#x09;", StringComparison.Ordinal)
            : escaped;
    }

    private static string XmlText(object value) => value switch
    {
        byte[] bytes => Convert.ToBase64String(bytes),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    private static SelectStmt? FirstSelect(QueryStmt query) => query switch
    {
        SelectStmt select => select,
        WithStmt with => FirstSelect(with.Body),
        OptionQueryStmt option => FirstSelect(option.Query),
        SetOpStmt set => FirstSelect(set.Left),
        _ => null,
    };

    private static bool IsXmlValued(Expr? expr) => expr switch
    {
        ScalarSubquery { Select: ForXmlStmt { Type: true } } => true,
        CastExpr cast => cast.TypeName.Equals("xml", StringComparison.OrdinalIgnoreCase),
        Call call => call.Name.Equals("XML_QUERY", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private QueryResult ForXml(ForXmlStmt statement, EvalContext? outer)
    {
        var result = RunQuery(statement.Query, outer);
        var column = statement.Type ? string.Empty : "XML_F52E2B61-18A1-11d1-B105-00805F49916B";
        if (result.Rows.Count == 0)
        {
            return new QueryResult([column], [], 0);
        }

        // A column has a name when it is aliased or is a column reference; an expression without an alias has none.
        var select = FirstSelect(statement.Query);
        var items = select is not null && !select.Items.Any(i => i.Star) && select.Items.Count == result.Columns.Length ? select.Items : null;
        var names = result.Columns.Select((c, i) => items is null ? c : items[i].Alias ?? (items[i].Expr is ColumnRef reference ? reference.Column : null)).ToArray();
        var xml = result.Columns.Select((_, i) => items is not null && IsXmlValued(items[i].Expr)).ToArray();

        var top = new XmlNodeBuilder(string.Empty);
        switch (statement.Mode)
        {
            case "PATH":
                foreach (var row in result.Rows)
                {
                    top.Content.Add(PathRow(statement, names, xml, row));
                }

                break;
            case "RAW":
                foreach (var row in result.Rows)
                {
                    top.Content.Add(RawRow(statement, names, xml, row));
                }

                break;
            default:
                AutoRows(statement, select, items, names, result.Rows, top);
                break;
        }

        if (statement.XsiNil)
        {
            var holders = statement.Root is null ? top.Content.OfType<XmlNodeBuilder>().ToList() : [];
            foreach (var holder in holders.Where(h => h.Name.Length > 0))
            {
                holder.Attributes.Insert(0, ("xmlns:xsi", XsiNamespace));
            }
        }

        var text = new StringBuilder();
        if (statement.Root is { } root)
        {
            var wrapper = new XmlNodeBuilder(XmlConvert.EncodeName(root));
            if (statement.XsiNil)
            {
                wrapper.Attributes.Add(("xmlns:xsi", XsiNamespace));
            }

            wrapper.Content.AddRange(top.Content);
            wrapper.Write(text);
        }
        else
        {
            top.Write(text);
        }

        return new QueryResult([column], [[text.ToString()]], 0);
    }

    private static void AddNil(XmlNodeBuilder parent, string name)
    {
        var nil = new XmlNodeBuilder(XmlConvert.EncodeName(name));
        nil.Attributes.Add(("xsi:nil", "true"));
        parent.Content.Add(nil);
    }

    private static XmlNodeBuilder PathRow(ForXmlStmt statement, string?[] names, bool[] xml, object?[] values)
    {
        var row = new XmlNodeBuilder(XmlConvert.EncodeName(statement.Element ?? "row") ?? string.Empty);
        for (var i = 0; i < values.Length; i++)
        {
            var path = names[i] is null or "*" or "text()" or "node()" ? [] : names[i]!.Split('/');
            var last = path.Length == 0 ? string.Empty : path[^1];
            var text = last is "text()" or "node()" or "*";
            var attribute = last.StartsWith('@');
            if (last.EndsWith("()", StringComparison.Ordinal) && !text)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"FOR XML PATH does not support {last} columns.");
            }

            if (values[i] is null)
            {
                if (statement.XsiNil && path.Length > 0 && !text && !attribute)
                {
                    var holder = path[..^1].Aggregate(row, (node, segment) => node.Child(XmlConvert.EncodeName(segment)!));
                    AddNil(holder, last);
                }

                continue;
            }

            var target = (text || attribute ? path.SkipLast(1) : path).Aggregate(row, (node, segment) => node.Child(XmlConvert.EncodeName(segment)!));
            if (attribute)
            {
                if (target.Name.Length == 0)
                {
                    throw XmlError("PATH('') has no element to hold an attribute.");
                }

                target.Attribute(XmlConvert.EncodeName(last[1..])!, XmlText(values[i]!));
            }
            else
            {
                target.Content.Add(xml[i] ? XmlText(values[i]!) : Escape(XmlText(values[i]!), attribute: false));
            }
        }

        return row;
    }

    private static XmlNodeBuilder RawRow(ForXmlStmt statement, string?[] names, bool[] xml, object?[] values)
    {
        var row = new XmlNodeBuilder(XmlConvert.EncodeName(statement.Element ?? "row")!);
        for (var i = 0; i < values.Length; i++)
        {
            AddColumn(statement, row, names[i] ?? throw XmlError("RAW mode needs a name for every column."), xml[i], values[i]);
        }

        return row;
    }

    private static void AddColumn(ForXmlStmt statement, XmlNodeBuilder row, string name, bool xml, object? value)
    {
        if (value is null)
        {
            if (statement is { Elements: true, XsiNil: true })
            {
                AddNil(row, name);
            }

            return;
        }

        if (statement.Elements || xml)
        {
            var child = new XmlNodeBuilder(XmlConvert.EncodeName(name)!);
            child.Content.Add(xml ? XmlText(value) : Escape(XmlText(value), attribute: false));
            row.Content.Add(child);
        }
        else
        {
            row.Attribute(XmlConvert.EncodeName(name)!, XmlText(value));
        }
    }

    /// <summary>AUTO: one element level for each table, in the order their columns appear; equal parent rows are merged.</summary>
    private static void AutoRows(ForXmlStmt statement, SelectStmt? select, IReadOnlyList<SelectItem>? items, string?[] names, List<object?[]> rows, XmlNodeBuilder top)
    {
        if (select?.From is not { } from)
        {
            throw XmlError("AUTO mode needs a table.");
        }

        var levels = new List<(string Alias, List<int> Columns)>();
        var tables = new string?[names.Length];
        for (var i = 0; i < names.Length; i++)
        {
            tables[i] = select.Joins.Count == 0 ? from.Alias : (items?[i].Expr as ColumnRef)?.Table;
            if (select.Joins.Count > 0 && (items is null || (items[i].Expr is ColumnRef && tables[i] is null)))
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "FOR XML AUTO over a join needs columns qualified by their table.");
            }
        }

        for (var i = 0; i < names.Length; i++)
        {
            // A computed column belongs to the level of the column before it, or of the first table.
            var table = tables[i] ?? (i > 0 ? tables[i - 1] : tables.FirstOrDefault(t => t is not null)) ?? from.Alias;
            tables[i] = table;
            var level = levels.FindIndex(l => l.Alias.Equals(table, StringComparison.OrdinalIgnoreCase));
            if (level < 0)
            {
                levels.Add((table, []));
                level = levels.Count - 1;
            }

            levels[level].Columns.Add(i);
        }

        var open = new (XmlNodeBuilder Node, object?[] Values)?[levels.Count];
        foreach (var row in rows)
        {
            var parent = top;
            var same = true;
            for (var level = 0; level < levels.Count; level++)
            {
                var values = levels[level].Columns.Select(i => row[i]).ToArray();
                same = same && level < levels.Count - 1 && open[level] is { } held && KeyComparer.Instance.Equals(held.Values, values);
                if (!same)
                {
                    var node = new XmlNodeBuilder(XmlConvert.EncodeName(levels[level].Alias)!);
                    foreach (var i in levels[level].Columns)
                    {
                        AddColumn(statement, node, names[i] ?? throw XmlError("AUTO mode needs a name for every column."), IsXmlValued(items?[i].Expr), row[i]);
                    }

                    parent.Content.Add(node);
                    open[level] = (node, values);
                }

                parent = open[level]!.Value.Node;
            }
        }
    }
}
