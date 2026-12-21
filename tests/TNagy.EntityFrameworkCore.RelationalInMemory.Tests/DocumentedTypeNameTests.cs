using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Type names from the documentation of each emulated database. Each one is accepted by CREATE TABLE, and an
/// unknown name is rejected with NotSupported rather than stored as text.
/// </summary>
[TestClass]
public class DocumentedTypeNameTests : RelationalInMemoryTestBase
{
    private static readonly string[] Documented =
    [
        "bit",
        "tinyint",
        "smallint",
        "int",
        "bigint",
        "decimal(18, 2)",
        "numeric(10, 0)",
        "money",
        "smallmoney",
        "float",
        "real",
        "date",
        "time",
        "datetime",
        "datetime2",
        "smalldatetime",
        "datetimeoffset",
        "char(10)",
        "varchar(max)",
        "nchar(10)",
        "nvarchar(50)",
        "text",
        "ntext",
        "binary(16)",
        "varbinary(max)",
        "image",
        "rowversion",
        "uniqueidentifier",
        "xml",
        "sql_variant",
        "hierarchyid",
        "geography",
        "geometry",
        "smallserial",
        "serial",
        "bigserial",
        "boolean",
        "double precision",
        "numeric(12, 4)",
        "character varying(30)",
        "character(3)",
        "bytea",
        "timestamp",
        "timestamp with time zone",
        "interval",
        "uuid",
        "json",
        "jsonb",
        "inet",
        "cidr",
        "macaddr",
        "macaddr8",
        "tsvector",
        "tsquery",
        "point",
        "int4range",
        "bit varying(8)",
        "varbit",
        "tinyint(1)",
        "mediumint",
        "year",
        "float(7, 4)",
        "double",
        "longtext",
        "mediumtext",
        "tinytext",
        "tinyblob",
        "mediumblob",
        "longblob",
        "datetime(6)",
        "time(6)",
        "enum",
        "set",
        "json",
        "inet4",
        "inet6",
        "NUMBER",
        "NUMBER(10)",
        "NUMBER(10, 2)",
        "BINARY_FLOAT",
        "BINARY_DOUBLE",
        "VARCHAR2(40)",
        "NVARCHAR2(40)",
        "CLOB",
        "NCLOB",
        "LONG",
        "RAW(16)",
        "LONG RAW",
        "BLOB",
        "ROWID",
        "TIMESTAMP(6) WITH TIME ZONE",
        "INTERVAL DAY TO SECOND",
        "INTERVAL YEAR TO MONTH",
        "BFILE",
        "XMLTYPE",
        "SMALLINT",
        "DECIMAL(10, 2)",
        "DECFLOAT(16)",
        "CHARACTER(5)",
        "VARCHAR(20)",
        "CHAR(36) FOR BIT DATA",
        "GRAPHIC(4)",
        "VARGRAPHIC(20)",
        "DBCLOB(10K)",
        "TIME",
        "TIMESTAMP",
        "DATE",
        "XML",
        "INTEGER",
        "NUMERIC",
        "REAL",
        "DOUBLE",
        "TEXT",
        "BLOB",
    ];

    [TestMethod]
    public void EveryDocumentedTypeName_IsAccepted()
    {
        using var context = CreateContext();
        context.Database.OpenConnection();
        var failures = new List<string>();
        var index = 0;
        foreach (var type in Documented)
        {
            try
            {
                using var command = context.Database.GetDbConnection().CreateCommand();
                command.CommandText = $"CREATE TABLE \"T{index++}\" (\"V\" {type})";
                command.ExecuteNonQuery();
            }
            catch (Exception exception)
            {
                failures.Add($"{type}: {exception.Message}");
            }
        }

        Assert.AreEqual(0, failures.Count, "\n" + string.Join("\n", failures));
    }

    [TestMethod]
    public void UnknownTypeName_IsRejected_WithNotSupported()
    {
        using var context = CreateContext();
        context.Database.OpenConnection();
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "CREATE TABLE \"Bogus\" (\"V\" FROBNITZ)";

        var exception = Assert.ThrowsExactly<RelationalInMemoryException>(() => command.ExecuteNonQuery());

        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, exception.Code);
    }
}
