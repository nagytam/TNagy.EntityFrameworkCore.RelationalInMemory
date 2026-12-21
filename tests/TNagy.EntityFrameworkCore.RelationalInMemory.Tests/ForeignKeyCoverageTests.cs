using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class ForeignKeyCoverageTests : CoverageTestBase
{
    [TestMethod]
    public void CompositeForeignKey_RejectsGradeWithoutEnrollment()
    {
        using var context = CreateContext();
        context.Grades.Add(new Grade { StudentId = 1, CourseCode = "NONE", Score = 50 });

        var ex = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, ErrorCodeOf(ex));
    }

    [TestMethod]
    public void CompositeForeignKey_AcceptsGradeWithMatchingEnrollment()
    {
        using var context = SeedEnrollment();
        context.Grades.Add(new Grade { StudentId = 1, CourseCode = "MATH", Score = 90 });
        context.SaveChanges();

        Assert.AreEqual(1, context.Grades.Count());
    }

    [TestMethod]
    public void CompositeForeignKey_CascadesWhenEnrollmentIsDeleted()
    {
        using var context = SeedEnrollment();
        context.Grades.Add(new Grade { StudentId = 1, CourseCode = "MATH", Score = 90 });
        context.SaveChanges();

        context.Enrollments.Remove(context.Enrollments.Single());
        context.SaveChanges();

        Assert.AreEqual(0, context.Grades.Count());
    }

    [TestMethod]
    public void CompositeForeignKey_PartialMatch_IsRejected()
    {
        using var context = SeedEnrollment();
        context.Courses.Add(new Course { Code = "BIO" });
        context.SaveChanges();

        // Student 1 is enrolled in MATH, not BIO: a match on one column is not enough.
        var ex = Assert.ThrowsExactly<RelationalInMemoryException>(() =>
            context.Database.ExecuteSqlRaw("INSERT INTO Grades (StudentId, CourseCode, Score) VALUES (1, 'BIO', 70)"));

        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, ex.Code);
    }

    [TestMethod]
    public void SelfReference_RejectsMissingManager()
    {
        using var context = CreateContext();
        context.Employees.Add(new StaffMember { Name = "orphan", ManagerId = 999 });

        var ex = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, ErrorCodeOf(ex));
    }

    [TestMethod]
    public void SelfReference_AcceptsNullManager_AndExistingManager()
    {
        using var context = CreateContext();
        var boss = new StaffMember { Name = "boss" };
        context.Employees.Add(boss);
        context.SaveChanges();
        context.Employees.Add(new StaffMember { Name = "report", ManagerId = boss.Id });
        context.Employees.Add(new StaffMember { Name = "top" });
        context.SaveChanges();

        Assert.AreEqual(3, context.Employees.Count());
    }

    [TestMethod]
    public void SelfReference_DeletingManager_SetsReportsToNull()
    {
        using var context = CreateContext();
        var boss = new StaffMember { Name = "boss" };
        context.Employees.Add(boss);
        context.SaveChanges();
        context.Employees.Add(new StaffMember { Name = "report", ManagerId = boss.Id });
        context.SaveChanges();

        context.Employees.Remove(boss);
        context.SaveChanges();

        Assert.IsNull(context.Employees.Single().ManagerId);
    }

    [TestMethod]
    public void AlternateKeyForeignKey_RejectsUnknownCode()
    {
        using var context = CreateContext();
        context.Invoices.Add(new Invoice { AccountCode = "NOPE" });

        var ex = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, ErrorCodeOf(ex));
    }

    [TestMethod]
    public void AlternateKeyForeignKey_AcceptsKnownCode()
    {
        using var context = CreateContext();
        context.Accounts.Add(new Account { Code = "ACC-1" });
        context.SaveChanges();
        context.Invoices.Add(new Invoice { AccountCode = "ACC-1" });
        context.SaveChanges();

        Assert.AreEqual(1, context.Invoices.Count());
    }

    [TestMethod]
    public void AlternateKeyForeignKey_RestrictBlocksDeletingReferencedAccount()
    {
        using var context = CreateContext();
        context.Accounts.Add(new Account { Code = "ACC-2" });
        context.SaveChanges();
        context.Invoices.Add(new Invoice { AccountCode = "ACC-2" });
        context.SaveChanges();

        var ex = Assert.ThrowsExactly<RelationalInMemoryException>(() =>
            context.Database.ExecuteSqlRaw("DELETE FROM Accounts WHERE Code = 'ACC-2'"));

        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, ex.Code, ex.Message);
        StringAssert.Contains(ex.Message, "FOREIGN KEY constraint failed");
    }

    [TestMethod]
    public void AlternateKeyForeignKey_RejectsChangingReferencedKey()
    {
        using var context = CreateContext();
        context.Accounts.Add(new Account { Code = "ACC-3" });
        context.SaveChanges();
        context.Invoices.Add(new Invoice { AccountCode = "ACC-3" });
        context.SaveChanges();

        var ex = Assert.ThrowsExactly<RelationalInMemoryException>(() =>
            context.Database.ExecuteSqlRaw("UPDATE Accounts SET Code = 'ACC-4' WHERE Code = 'ACC-3'"));

        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, ex.Code, ex.Message);
        StringAssert.Contains(ex.Message, "FOREIGN KEY constraint failed");
    }

    [TestMethod]
    public void ForeignKeyCheck_IsCleanAfterValidWrites()
    {
        using var context = SeedEnrollment();
        context.Grades.Add(new Grade { StudentId = 1, CourseCode = "MATH", Score = 80 });
        context.SaveChanges();

        Assert.AreEqual(0, Pragma(context, "PRAGMA foreign_key_check").Count);
    }

    [TestMethod]
    public void ForeignKeys_AreDeclaredInTheSchema()
    {
        using var context = CreateContext();

        var fks = Pragma(context, "PRAGMA foreign_key_list('Grades')");
        Assert.AreEqual(2, fks.Count, "one composite foreign key contributes two rows");
        Assert.IsTrue(fks.All(fk => (string)fk["on_delete"] == "CASCADE"));
    }

    [TestMethod]
    public void CheckConstraint_RejectsScoreAboveRange()
    {
        using var context = SeedEnrollment();
        context.Grades.Add(new Grade { StudentId = 1, CourseCode = "MATH", Score = 101 });

        var ex = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.CheckViolation, ErrorCodeOf(ex));
    }

    private CoverageDbContext SeedEnrollment()
    {
        var context = CreateContext();
        context.Students.Add(new Student { Id = 1, Name = "s" });
        context.Courses.Add(new Course { Code = "MATH" });
        context.SaveChanges();
        context.Enrollments.Add(new Enrollment { StudentId = 1, CourseCode = "MATH" });
        context.SaveChanges();
        return context;
    }
}
