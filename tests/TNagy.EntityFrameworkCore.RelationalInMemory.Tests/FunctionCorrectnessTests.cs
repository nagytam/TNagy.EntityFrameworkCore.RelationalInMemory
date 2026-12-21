using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Scalar and aggregate functions whose results were wrong or incomplete: SUBSTR at position zero, TRIM with a character
/// set, GROUP_CONCAT with a separator, the byte length of blobs, IIF, INSTR and STRING_AGG. Each result is compared with
/// real SQLite where SQLite defines it, and with the value the documented rule gives otherwise.
/// </summary>
[TestClass]
public class FunctionCorrectnessTests : SqlFeatureTestBase
{
    private static readonly string[] People =
    [
        "CREATE TABLE person (name TEXT, team TEXT)",
        "INSERT INTO person (name, team) VALUES ('Ada', 'red'), ('Ben', 'blue'), ('Cy', 'red'), (NULL, 'blue')",
    ];

    private void AssertValue(string expression, string expected)
    {
        using var context = OpenEngine();
        AssertRows(Read(context, "SELECT " + expression), expected);
    }

    [TestMethod]
    public void Substr_PositionZero_ShortensTheLengthByOne()
    {
        // Position zero is the place before the first character: substr('abc', 0, 2) keeps only 'a'.
        AssertValue("SUBSTR('abc', 0, 2)", "a");
        AssertMatchesSqlite([], "SELECT SUBSTR('abc', 0, 2), SUBSTR('abc', 0), SUBSTR('abc', 0, 1)");
    }

    [TestMethod]
    public void Substr_NegativeStart_CountsFromTheEnd()
    {
        AssertValue("SUBSTR('abcdef', -3, 2)", "de");
        AssertMatchesSqlite([], "SELECT SUBSTR('abcdef', -3, 2), SUBSTR('abc', -5), SUBSTR('abc', -1)");
    }

    [TestMethod]
    public void Substr_NegativeLength_ReturnsTheCharactersBeforeTheStart()
    {
        AssertValue("SUBSTR('abcdef', 4, -2)", "bc");
        AssertMatchesSqlite([], "SELECT SUBSTR('abcdef', 4, -2)");
    }

    [TestMethod]
    public void Substr_PastTheEnd_IsEmpty_AndANullArgumentIsNull()
    {
        AssertMatchesSqlite([], "SELECT SUBSTR('abc', 4), SUBSTR('abc', 2, 0), SUBSTR('abc', 1, NULL), SUBSTR(NULL, 1)");
        AssertValue("SUBSTR('abc', 4)", string.Empty);
    }

    [TestMethod]
    public void Trim_WithACharacterSet_RemovesOnlyThoseCharacters()
    {
        AssertValue("TRIM('xxyhixy', 'xy')", "hi");
        AssertValue("LTRIM('xxyhixy', 'xy')", "hixy");
        AssertValue("RTRIM('xxyhixy', 'xy')", "xxyhi");
        AssertMatchesSqlite([], "SELECT TRIM('xxyhixy', 'xy'), LTRIM('xxyhixy', 'xy'), RTRIM('xxyhixy', 'xy')");
    }

    [TestMethod]
    public void Trim_WithoutACharacterSet_RemovesSpaces()
    {
        AssertValue("TRIM('  hi  ')", "hi");
        AssertMatchesSqlite([], "SELECT TRIM('  hi  '), LTRIM('  hi  '), RTRIM('  hi  ')");
    }

    [TestMethod]
    public void GroupConcat_UsesTheSeparatorArgument()
    {
        using var context = OpenEngine();
        foreach (var statement in People)
        {
            Exec(context, statement);
        }

        AssertRows(Read(context, "SELECT GROUP_CONCAT(name, '; ') FROM person WHERE team = 'red'"), "Ada; Cy");
        AssertRows(Read(context, "SELECT GROUP_CONCAT(name) FROM person WHERE team = 'red'"), "Ada,Cy");
        AssertMatchesSqlite(People, "SELECT team, GROUP_CONCAT(name, '/') FROM person GROUP BY team ORDER BY team", ordered: true);
    }

    [TestMethod]
    public void StringAgg_JoinsTheValuesWithTheDelimiter_AndSkipsNulls()
    {
        using var context = OpenEngine();
        foreach (var statement in People)
        {
            Exec(context, statement);
        }

        AssertRows(Read(context, "SELECT team, STRING_AGG(name, ', ') FROM person GROUP BY team ORDER BY team"), "blue|Ben", "red|Ada, Cy");
    }

    [TestMethod]
    public void Length_OfABlob_IsItsByteCount()
    {
        AssertValue("LENGTH(X'0102FF')", "3");
        AssertValue("LENGTH('abc')", "3");
        AssertMatchesSqlite([], "SELECT LENGTH(X'0102FF'), LENGTH('abc'), LENGTH(NULL)");
    }

    [TestMethod]
    public void Iif_ChoosesByTheCondition()
    {
        AssertValue("IIF(1 > 0, 'yes', 'no')", "yes");
        AssertValue("IIF(NULL, 'yes', 'no')", "no");
        AssertValue("IIF(0, 'yes', 'no')", "no");
        AssertMatchesSqlite([], "SELECT IIF(1 > 0, 'yes', 'no'), IIF(NULL, 'yes', 'no')");
    }

    [TestMethod]
    public void Instr_ReturnsTheOneBasedPositionOrZero()
    {
        AssertValue("INSTR('hello', 'll')", "3");
        AssertValue("INSTR('hello', 'z')", "0");
        AssertMatchesSqlite([], "SELECT INSTR('hello', 'll'), INSTR('hello', 'z'), INSTR('hello', NULL)");
    }

    [TestMethod]
    public void UnknownFunction_IsStillRejected()
    {
        using var context = OpenEngine();
        var error = ExpectEngineError(context, "SELECT NO_SUCH_FUNCTION(1)");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, error.Code);
    }
}
