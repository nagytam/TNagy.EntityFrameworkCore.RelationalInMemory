using System.IO;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Tier 2 features: sequences (CREATE SEQUENCE, NEXTVAL, CURRVAL, NEXT VALUE FOR), TRUNCATE TABLE, generated columns,
/// the vector type with its distance functions, and the UUID functions.
/// </summary>
[TestClass]
public class Tier2FeatureTests : SqlFeatureTestBase
{
    private static string Scalar(DbContext context, string expression) => Render(Read(context, "SELECT " + expression)[0]);

    private static void Setup(DbContext context, string[] statements)
    {
        foreach (var statement in statements)
        {
            Exec(context, statement);
        }
    }

    // ---- sequences ----

    [TestMethod]
    public void Sequence_NextvalCountsFromStartWithByIncrement()
    {
        using var context = OpenEngine();
        Exec(context, "CREATE SEQUENCE order_no START WITH 100 INCREMENT BY 5");
        AssertRows(Read(context, "SELECT NEXTVAL('order_no'), NEXTVAL('order_no'), NEXTVAL('order_no')"), "100|105|110");
    }

    [TestMethod]
    public void Sequence_NextValueForIsTheStandardForm()
    {
        using var context = OpenEngine();
        Exec(context, "CREATE SEQUENCE s");
        AssertRows(Read(context, "SELECT NEXT VALUE FOR s, NEXT VALUE FOR s"), "1|2");
    }

    [TestMethod]
    public void Sequence_CurrvalReturnsTheLastValue()
    {
        using var context = OpenEngine();
        Exec(context, "CREATE SEQUENCE s");
        Exec(context, "SELECT NEXTVAL('s')");
        Exec(context, "SELECT NEXTVAL('s')");
        AssertRows(Read(context, "SELECT CURRVAL('s')"), "2");
    }

    [TestMethod]
    public void Sequence_CurrvalBeforeNextvalIsAnError()
    {
        using var context = OpenEngine();
        Exec(context, "CREATE SEQUENCE s");
        var error = ExpectEngineError(context, "SELECT CURRVAL('s')");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
    }

    [TestMethod]
    public void Sequence_FeedsAColumnDefault()
    {
        using var context = OpenEngine();
        Setup(context, [
            "CREATE SEQUENCE ids START WITH 7",
            "CREATE TABLE item (id INTEGER PRIMARY KEY DEFAULT NEXTVAL('ids'), name TEXT)",
            "INSERT INTO item (name) VALUES ('a'), ('b')",
        ]);
        AssertRows(Read(context, "SELECT id, name FROM item ORDER BY id"), "7|a", "8|b");
    }

    [TestMethod]
    public void Sequence_ValuesAreNotGivenBackAfterARollback()
    {
        using var context = OpenEngine();
        Exec(context, "CREATE SEQUENCE s");
        Exec(context, "BEGIN");
        Exec(context, "SELECT NEXTVAL('s')");
        Exec(context, "ROLLBACK");
        AssertRows(Read(context, "SELECT NEXTVAL('s')"), "2");
    }

    [TestMethod]
    public void Sequence_CreateIfNotExistsKeepsTheExistingSequence()
    {
        using var context = OpenEngine();
        Exec(context, "CREATE SEQUENCE s START WITH 10");
        Exec(context, "CREATE SEQUENCE IF NOT EXISTS s START WITH 99");
        AssertRows(Read(context, "SELECT NEXTVAL('s')"), "10");
    }

    [TestMethod]
    public void Sequence_DropRemovesIt()
    {
        using var context = OpenEngine();
        Exec(context, "CREATE SEQUENCE s");
        Exec(context, "DROP SEQUENCE s");
        Exec(context, "DROP SEQUENCE IF EXISTS s");
        var error = ExpectEngineError(context, "SELECT NEXTVAL('s')");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, error.Code);
    }

    [TestMethod]
    public void Sequence_DuplicateCreateIsAnError()
    {
        using var context = OpenEngine();
        Exec(context, "CREATE SEQUENCE s");
        var error = ExpectEngineError(context, "CREATE SEQUENCE s");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, error.Code);
    }

    // ---- TRUNCATE ----

    [TestMethod]
    public void Truncate_RemovesEveryRow()
    {
        using var context = OpenEngine();
        Setup(context, [
            "CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT UNIQUE)",
            "INSERT INTO t (id, v) VALUES (1, 'a'), (2, 'b')",
            "TRUNCATE TABLE t",
        ]);
        AssertRows(Read(context, "SELECT COUNT(*) FROM t"), "0");
        Exec(context, "INSERT INTO t (id, v) VALUES (1, 'a')");
        AssertRows(Read(context, "SELECT id, v FROM t"), "1|a");
    }

    [TestMethod]
    public void Truncate_KeepsTheIdentityCounterUnlessRestarted()
    {
        using var context = OpenEngine();
        Setup(context, [
            "CREATE TABLE t (id INTEGER PRIMARY KEY AUTOINCREMENT, v TEXT)",
            "INSERT INTO t (v) VALUES ('a'), ('b')",
            "TRUNCATE TABLE t",
            "INSERT INTO t (v) VALUES ('c')",
        ]);
        AssertRows(Read(context, "SELECT id FROM t"), "3");

        Exec(context, "TRUNCATE TABLE t RESTART IDENTITY");
        Exec(context, "INSERT INTO t (v) VALUES ('d')");
        AssertRows(Read(context, "SELECT id FROM t"), "1");
    }

    [TestMethod]
    public void Truncate_IsRefusedWhileAnotherTableReferencesIt()
    {
        using var context = OpenEngine();
        Setup(context, [
            "PRAGMA foreign_keys = ON",
            "CREATE TABLE parent (id INTEGER PRIMARY KEY)",
            "CREATE TABLE child (id INTEGER PRIMARY KEY, parent_id INTEGER REFERENCES parent (id))",
            "INSERT INTO parent (id) VALUES (1)",
            "INSERT INTO child (id, parent_id) VALUES (1, 1)",
        ]);
        var error = ExpectEngineError(context, "TRUNCATE TABLE parent");
        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, error.Code);
    }

    // ---- generated columns ----

    [TestMethod]
    public void GeneratedColumn_IsComputedOnInsertAndUpdate()
    {
        using var context = OpenEngine();
        Setup(context, [
            "CREATE TABLE line (id INTEGER PRIMARY KEY, qty INTEGER, price INTEGER, total INTEGER GENERATED ALWAYS AS (qty * price) STORED)",
            "INSERT INTO line (id, qty, price) VALUES (1, 3, 5)",
        ]);
        AssertRows(Read(context, "SELECT total FROM line"), "15");

        Exec(context, "UPDATE line SET qty = 4 WHERE id = 1");
        AssertRows(Read(context, "SELECT total FROM line"), "20");
    }

    [TestMethod]
    public void GeneratedColumn_MySqlAsSyntaxIsAccepted()
    {
        using var context = OpenEngine();
        Setup(context, [
            "CREATE TABLE person (first_name TEXT, last_name TEXT, full_name TEXT AS (first_name || ' ' || last_name) VIRTUAL)",
            "INSERT INTO person (first_name, last_name) VALUES ('Ada', 'Lovelace')",
        ]);
        AssertRows(Read(context, "SELECT full_name FROM person"), "Ada Lovelace");
    }

    [TestMethod]
    public void GeneratedColumn_CanBeFiltered()
    {
        using var context = OpenEngine();
        Setup(context, [
            "CREATE TABLE line (id INTEGER PRIMARY KEY, qty INTEGER, price INTEGER, total INTEGER GENERATED ALWAYS AS (qty * price))",
            "INSERT INTO line (id, qty, price) VALUES (1, 1, 1), (2, 5, 10), (3, 2, 2)",
        ]);
        AssertRows(Read(context, "SELECT id FROM line WHERE total > 5 ORDER BY id"), "2");
    }

    [TestMethod]
    public void GeneratedColumn_CannotBeWritten()
    {
        using var context = OpenEngine();
        Setup(context, [
            "CREATE TABLE line (id INTEGER PRIMARY KEY, qty INTEGER, total INTEGER GENERATED ALWAYS AS (qty * 2))",
        ]);
        var insert = ExpectEngineError(context, "INSERT INTO line (id, qty, total) VALUES (1, 1, 9)");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, insert.Code);

        var update = ExpectEngineError(context, "UPDATE line SET total = 9");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, update.Code);
    }

    // ---- vectors ----

    [TestMethod]
    public void Vector_StoresTheCanonicalTextAndChecksTheDimension()
    {
        using var context = OpenEngine();
        Setup(context, [
            "CREATE TABLE doc (id INTEGER PRIMARY KEY, emb VECTOR(3))",
            "INSERT INTO doc (id, emb) VALUES (1, '[1, 2.5, -3]')",
        ]);
        AssertRows(Read(context, "SELECT emb FROM doc"), "[1,2.5,-3]");

        var error = ExpectEngineError(context, "INSERT INTO doc (id, emb) VALUES (2, '[1,2]')");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
    }

    [TestMethod]
    public void VectorDistance_EuclideanCosineAndDot()
    {
        using var context = OpenEngine();
        Assert.AreEqual("5", Scalar(context, "VECTOR_DISTANCE('euclidean', '[0,0]', '[3,4]')"));
        Assert.AreEqual("0", Scalar(context, "VECTOR_DISTANCE('cosine', '[1,0]', '[2,0]')"));
        Assert.AreEqual("1", Scalar(context, "VECTOR_DISTANCE('cosine', '[1,0]', '[0,1]')"));
        Assert.AreEqual("-11", Scalar(context, "VECTOR_DISTANCE('dot', '[1,2]', '[3,4]')"));
        Assert.AreEqual("5", Scalar(context, "VECTOR_NORM('[3,4]')"));
    }

    [TestMethod]
    public void VectorDistance_MariaDbNamesWork()
    {
        using var context = OpenEngine();
        Assert.AreEqual("0", Scalar(context, "VEC_DISTANCE_COSINE('[1,0]', '[5,0]')"));
        Assert.AreEqual("5", Scalar(context, "VEC_DISTANCE_EUCLIDEAN('[0,0]', '[3,4]')"));
    }

    [TestMethod]
    public void VectorDistance_RanksRowsBySimilarity()
    {
        using var context = OpenEngine();
        Setup(context, [
            "CREATE TABLE doc (id INTEGER PRIMARY KEY, emb VECTOR(2))",
            "INSERT INTO doc (id, emb) VALUES (1, '[1,0]'), (2, '[0,1]'), (3, '[0.9,0.1]')",
        ]);
        AssertRows(
            Read(context, "SELECT id FROM doc ORDER BY VECTOR_DISTANCE('euclidean', emb, '[1,0]'), id"),
            "1", "3", "2");
    }

    [TestMethod]
    public void VectorDistance_DimensionMismatchIsAnError()
    {
        using var context = OpenEngine();
        var error = ExpectEngineError(context, "SELECT VECTOR_DISTANCE('cosine', '[1,2]', '[1,2,3]')");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
    }

    // ---- UUID ----

    [TestMethod]
    public void Uuid_NewidAndGenRandomUuidAreDistinct36CharacterTexts()
    {
        using var context = OpenEngine();
        var rows = Read(context, "SELECT NEWID(), NEWID(), GEN_RANDOM_UUID()");
        var first = (string)rows[0][0]!;
        Assert.AreEqual(36, first.Length);
        Assert.AreNotEqual(first, rows[0][1]);
        Assert.AreNotEqual(first, rows[0][2]);
    }

    [TestMethod]
    public void Uuid_V7CarriesTheVersionAndSortsByTime()
    {
        using var context = OpenEngine();
        var first = (string)Read(context, "SELECT UUIDV7()")[0][0]!;
        Thread.Sleep(20);
        var second = (string)Read(context, "SELECT UUIDV7()")[0][0]!;

        Assert.AreEqual('7', first[14]);
        Assert.IsTrue(first[19] is '8' or '9' or 'a' or 'b');
        // The first 48 bits are the Unix time in milliseconds, so a later UUID sorts after an earlier one.
        Assert.IsTrue(string.CompareOrdinal(first.Replace("-", "")[..12], second.Replace("-", "")[..12]) < 0);
    }

    [TestMethod]
    public void Backup_OmitsGeneratedValuesAndRestoresThemFromTheirExpression()
    {
        var file = Path.Combine(Path.GetTempPath(), $"rim-generated-{Guid.NewGuid():N}.xml");
        var targetName = $"{DatabaseName}-restored";
        try
        {
            using (var source = OpenEngine())
            {
                Setup(source, [
                    "CREATE TABLE line (id INTEGER PRIMARY KEY, qty INTEGER, price INTEGER, total INTEGER GENERATED ALWAYS AS (qty * price))",
                    "INSERT INTO line (id, qty, price) VALUES (1, 3, 5), (2, 2, 2)",
                ]);
                source.Database.BackupToXml(file);
            }

            using var target = OpenEngine(targetName);
            target.Database.RestoreFromXml(file);
            AssertRows(Read(target, "SELECT id, total FROM line ORDER BY id"), "1|15", "2|4");
        }
        finally
        {
            File.Delete(file);
            RelationalInMemoryDatabase.Drop(targetName);
        }
    }
}
