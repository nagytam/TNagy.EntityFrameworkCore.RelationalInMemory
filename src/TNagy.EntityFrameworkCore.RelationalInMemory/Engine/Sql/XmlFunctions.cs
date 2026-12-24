using System.Collections;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using System.Xml.XPath;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>
/// XML functions over the xml type, which is stored as its text. Construction (XMLELEMENT, XMLFOREST, XMLCONCAT), parsing
/// and serialising (XMLPARSE, XMLSERIALIZE), and XPath 1.0 queries (XPATH, XMLEXISTS, XMLQUERY and the method forms
/// .value, .query and .exist, which the parser turns into XML_VALUE, XML_QUERY and XML_EXISTS).
/// </summary>
/// <remarks>
/// A text value that starts with '&lt;' and is well-formed is inserted into XMLELEMENT as markup; any other text is escaped.
/// Documents without a single root are read as a fragment wrapped in a root element.
/// </remarks>
internal static class XmlFunctions
{
    /// <summary>The first argument of an XMLATTRIBUTES pair in an XMLELEMENT call. The parser writes it; it is never data.</summary>
    internal const string AttributeMarker = "\u0001xmlattribute";

    public static bool TryInvoke(string name, object?[] args, out object? result)
    {
        result = null;
        switch (name.ToUpperInvariant())
        {
            case "XMLPARSE":
                ScalarFunctions.Arity(name, args, 1, 1);
                result = args[0] is null ? null : Parse(ScalarFunctions.S(args[0]!)).Text;
                return true;

            case "XMLSERIALIZE":
                ScalarFunctions.Arity(name, args, 1, 1);
                result = args[0] is null ? null : Parse(ScalarFunctions.S(args[0]!)).Text;
                return true;

            case "XMLCONCAT":
                result = string.Concat(args.Where(a => a is not null).Select(a => Fragment(ScalarFunctions.S(a!))));
                return true;

            case "XMLELEMENT":
                result = Element(args);
                return true;

            case "XMLFOREST":
                result = Forest(args);
                return true;

            // The function forms take (path, document), as in XPATH('/a', doc) and XMLEXISTS('/a' PASSING doc).
            case "XPATH":
                ScalarFunctions.Arity(name, args, 2, 2);
                result = args.Any(a => a is null) ? null : ArrayValues.Format(Select(args[1]!, args[0]!).Select(n => (object?)n));
                return true;

            case "XMLEXISTS":
                ScalarFunctions.Arity(name, args, 2, 2);
                result = args.Any(a => a is null) ? null : ScalarFunctions.Bool(Select(args[1]!, args[0]!).Count > 0);
                return true;

            case "XMLQUERY":
                ScalarFunctions.Arity(name, args, 2, 2);
                if (args.Any(a => a is null))
                {
                    return true;
                }

                var nodes = Select(args[1]!, args[0]!);
                result = nodes.Count == 0 ? null : string.Concat(nodes);
                return true;

            // The method forms, written by the parser for xml.exist(path) and so on, take (document, path).
            case "XML_EXISTS":
                ScalarFunctions.Arity(name, args, 2, 2);
                result = args.Any(a => a is null) ? null : ScalarFunctions.Bool(Select(args[0]!, args[1]!).Count > 0);
                return true;

            case "XML_QUERY":
                ScalarFunctions.Arity(name, args, 2, 2);
                if (args.Any(a => a is null))
                {
                    return true;
                }

                var queried = Select(args[0]!, args[1]!);
                result = queried.Count == 0 ? null : string.Concat(queried);
                return true;

            case "XML_VALUE":
                ScalarFunctions.Arity(name, args, 2, 2);
                if (args.Any(a => a is null))
                {
                    return true;
                }

                result = Select(args[0]!, args[1]!).Count == 0 ? null : Value(args[0]!, args[1]!);
                return true;

            default:
                return false;
        }
    }

    /// <summary>The text of a value: well-formed XML or a plain text. The XML is returned as it was written.</summary>
    private static (XDocument Document, string Text) Parse(string text)
    {
        try
        {
            return (XDocument.Parse(text), text);
        }
        catch (XmlException)
        {
            try
            {
                return (XDocument.Parse("<root>" + text + "</root>"), text);
            }
            catch (XmlException)
            {
                throw ScalarFunctions.Invalid("The value is not well-formed XML.");
            }
        }
    }

    private static string Fragment(string value)
    {
        if (!value.TrimStart().StartsWith('<'))
        {
            return new XText(value).ToString();
        }

        try
        {
            return string.Concat(XDocument.Parse("<root>" + value + "</root>").Root!.Nodes().Select(n => n.ToString(SaveOptions.DisableFormatting)));
        }
        catch (XmlException)
        {
            return new XText(value).ToString();
        }
    }

    /// <summary>XMLELEMENT(NAME name [, XMLATTRIBUTES(...)] [, content ...]).</summary>
    private static string Element(object?[] args)
    {
        if (args.Length == 0 || args[0] is null)
        {
            throw ScalarFunctions.Invalid("XMLELEMENT needs a name.");
        }

        var element = new XElement(ScalarFunctions.S(args[0]!));
        for (var i = 1; i < args.Length;)
        {
            if (args[i] is string marker && marker == AttributeMarker)
            {
                if (i + 2 >= args.Length)
                {
                    throw ScalarFunctions.Invalid("XMLATTRIBUTES takes value AS name pairs.");
                }

                if (args[i + 2] is not null)
                {
                    element.Add(new XAttribute(ScalarFunctions.S(args[i + 1]!), ScalarFunctions.S(args[i + 2]!)));
                }

                i += 3;
                continue;
            }

            switch (args[i])
            {
                case null:
                    break;
                case string text when text.TrimStart().StartsWith('<'):
                    foreach (var node in XDocument.Parse("<root>" + text + "</root>").Root!.Nodes().ToList())
                    {
                        element.Add(node);
                    }

                    break;
                case var value:
                    element.Add(new XText(ScalarFunctions.S(value)));
                    break;
            }

            i++;
        }

        return element.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>XMLFOREST(value AS name, ...): one element per non-NULL value.</summary>
    private static string Forest(object?[] args)
    {
        if (args.Length % 2 != 0)
        {
            throw ScalarFunctions.Invalid("XMLFOREST takes value AS name pairs.");
        }

        var parts = new List<string>();
        for (var i = 0; i < args.Length; i += 2)
        {
            if (args[i + 1] is not null)
            {
                parts.Add(new XElement(ScalarFunctions.S(args[i]!), ScalarFunctions.S(args[i + 1]!)).ToString(SaveOptions.DisableFormatting));
            }
        }

        return string.Concat(parts);
    }

    /// <summary>The nodes that an XPath selects, each as its XML text (attributes and text as their values).</summary>
    private static List<string> Select(object document, object path)
    {
        var selected = Evaluate(document, path);
        return selected is IEnumerable items and not string
            ? items.Cast<object>().OfType<XObject>().Select(NodeText).ToList()
            : [ScalarFunctions.S(selected)];
    }

    /// <summary>Evaluates an XPath against the document. A node set comes back as an enumerable of nodes.</summary>
    private static object Evaluate(object document, object path)
    {
        var xml = Parse(ScalarFunctions.S(document)).Document;
        try
        {
            return xml.XPathEvaluate(ScalarFunctions.S(path));
        }
        catch (XPathException exception)
        {
            throw ScalarFunctions.Invalid($"Invalid XPath: {exception.Message}");
        }
    }

    private static string NodeText(XObject node) => node switch
    {
        XElement element => element.ToString(SaveOptions.DisableFormatting),
        XAttribute attribute => attribute.Value ?? string.Empty,
        XText text => text.Value ?? string.Empty,
        _ => node.ToString() ?? string.Empty,
    };

    /// <summary>The string value of the first selected node, as .value() returns it.</summary>
    private static string Value(object document, object path)
    {
        var first = Evaluate(document, path);
        return first is IEnumerable items and not string
            ? items.Cast<object>().OfType<XObject>().Select(n => n switch { XElement e => e.Value, XDocument d => d.Root!.Value, _ => NodeText(n) }).First()
            : ScalarFunctions.S(first);
    }
}
