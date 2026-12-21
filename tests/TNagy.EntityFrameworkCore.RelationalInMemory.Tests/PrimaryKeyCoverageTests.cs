using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class PrimaryKeyCoverageTests : CoverageTestBase
{
    [TestMethod]
    public void GeneratedIntegerKeys_AreUniqueAndAssigned()
    {
        using var context = CreateContext();
        context.Students.AddRange(new Student { Name = "a" }, new Student { Name = "b" }, new Student { Name = "c" });
        context.SaveChanges();

        var ids = context.Students.Select(s => s.Id).ToList();

        Assert.AreEqual(3, ids.Distinct().Count());
        Assert.IsTrue(ids.All(id => id > 0));
    }

    [TestMethod]
    public void IntegerPrimaryKey_IsDeclaredInTheSchema()
    {
        using var context = CreateContext();

        var pk = Pragma(context, "PRAGMA table_info('Students')").Single(c => Convert.ToInt64(c["pk"]) > 0);
        Assert.AreEqual("Id", pk["name"]);
    }

    [TestMethod]
    public void DuplicateIntegerPrimaryKey_IsRejectedByTheDatabase()
    {
        using var context = CreateContext();
        context.Students.Add(new Student { Id = 42, Name = "first" });
        context.SaveChanges();

        var ex = Assert.ThrowsExactly<RelationalInMemoryException>(() =>
            context.Database.ExecuteSqlRaw("INSERT INTO Students (Id, Name) VALUES (42, 'second')"));

        Assert.AreEqual(RelationalInMemoryErrorCode.PrimaryKeyViolation, ex.Code);
    }

    [TestMethod]
    public void StringPrimaryKey_RejectsDuplicates()
    {
        using var context = CreateContext();
        context.Courses.Add(new Course { Code = "CS101", Title = "Intro" });
        context.SaveChanges();

        // A fresh context: the change tracker would reject the duplicate before it reaches the database.
        using var second = CreateContext();
        second.Courses.Add(new Course { Code = "CS101", Title = "Duplicate" });
        var ex = Assert.ThrowsExactly<DbUpdateException>(() => second.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.PrimaryKeyViolation, ErrorCodeOf(ex));
    }

    [TestMethod]
    public void StringPrimaryKey_RejectsNull_AtTheDatabase()
    {
        // SQLite allows NULL in non-integer primary keys unless the column is NOT NULL.
        using var context = CreateContext();

        var ex = Assert.ThrowsExactly<RelationalInMemoryException>(() =>
            context.Database.ExecuteSqlRaw("INSERT INTO Courses (Code, Title) VALUES (NULL, 'no key')"));

        Assert.AreEqual(RelationalInMemoryErrorCode.NotNullViolation, ex.Code);
    }

    [TestMethod]
    public void CompositePrimaryKey_RejectsDuplicatePair()
    {
        using var context = CreateContext();
        context.Students.Add(new Student { Id = 1, Name = "s" });
        context.Courses.Add(new Course { Code = "MATH", Title = "Math" });
        context.SaveChanges();
        context.Enrollments.Add(new Enrollment { StudentId = 1, CourseCode = "MATH" });
        context.SaveChanges();

        var ex = Assert.ThrowsExactly<RelationalInMemoryException>(() =>
            context.Database.ExecuteSqlRaw("INSERT INTO Enrollments (StudentId, CourseCode) VALUES (1, 'MATH')"));

        Assert.AreEqual(RelationalInMemoryErrorCode.PrimaryKeyViolation, ex.Code);
    }

    [TestMethod]
    public void CompositePrimaryKey_AllowsSameColumnWithDifferentPartner()
    {
        using var context = CreateContext();
        context.Students.Add(new Student { Id = 1, Name = "s" });
        context.Courses.AddRange(new Course { Code = "A" }, new Course { Code = "B" });
        context.SaveChanges();

        context.Enrollments.AddRange(
            new Enrollment { StudentId = 1, CourseCode = "A" },
            new Enrollment { StudentId = 1, CourseCode = "B" });
        context.SaveChanges();

        Assert.AreEqual(2, context.Enrollments.Count());
    }

    [TestMethod]
    public void CompositePrimaryKey_IsDeclaredInTheSchema()
    {
        using var context = CreateContext();

        var pkColumns = Pragma(context, "PRAGMA table_info('Enrollments')")
            .Where(c => Convert.ToInt64(c["pk"]) > 0)
            .OrderBy(c => Convert.ToInt64(c["pk"]))
            .Select(c => (string)c["name"])
            .ToList();

        CollectionAssert.AreEqual(new[] { "StudentId", "CourseCode" }, pkColumns);
    }

    [TestMethod]
    public void PrimaryKey_CannotBeChangedWhileReferenced_ByRawSql()
    {
        using var context = CreateContext();
        context.Students.Add(new Student { Id = 5, Name = "s" });
        context.Courses.Add(new Course { Code = "BIO" });
        context.SaveChanges();
        context.Enrollments.Add(new Enrollment { StudentId = 5, CourseCode = "BIO" });
        context.SaveChanges();

        var ex = Assert.ThrowsExactly<RelationalInMemoryException>(() =>
            context.Database.ExecuteSqlRaw("UPDATE Students SET Id = 6 WHERE Id = 5"));

        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, ex.Code);
    }
}
