using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Syntax outside the engine's subset is rejected with an error, never run as something else.</summary>
[TestClass]
public class UnsupportedSqlTests : SqlFeatureTestBase
{
    private static readonly string[] Setup =
    [
        "CREATE TABLE t (id INTEGER PRIMARY KEY, a INTEGER)",
        "CREATE TABLE u (id INTEGER PRIMARY KEY, a INTEGER)",
        "INSERT INTO t (id, a) VALUES (1, 10)",
        "INSERT INTO u (id, a) VALUES (1, 20)",
    ];

    [TestMethod]
    [DataRow("SELECT ROW_NUMBER() OVER w FROM t WINDOW w AS (ORDER BY id)", RelationalInMemoryErrorCode.NotSupported)]
    [DataRow("SELECT SUM(a) OVER (ORDER BY a, id RANGE BETWEEN 1 PRECEDING AND CURRENT ROW) FROM t", RelationalInMemoryErrorCode.SyntaxError)]
    [DataRow("SELECT id FROM t WHERE ROW_NUMBER() OVER (ORDER BY id) = 1", RelationalInMemoryErrorCode.NotSupported)]
    [DataRow("MERGE INTO t USING u ON t.id = u.id WHEN MATCHED BY SOURCE THEN DELETE", RelationalInMemoryErrorCode.SyntaxError)]
    [DataRow("MERGE INTO t USING u ON t.id = u.id", RelationalInMemoryErrorCode.SyntaxError)]
    [DataRow("UPDATE t SET a = 1 FROM u WHERE t.id = u.id RETURNING t.a, u.a AS ua UNION SELECT 1", RelationalInMemoryErrorCode.SyntaxError)]
    public void Unsupported_Syntax_IsRejectedWithAnError(string sql, RelationalInMemoryErrorCode code)
    {
        using var context = OpenEngine();
        foreach (var statement in Setup)
        {
            Exec(context, statement);
        }

        var error = ExpectEngineError(context, sql);
        Assert.AreEqual(code, error.Code, sql);
    }
}
