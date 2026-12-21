using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class TransactionCoverageTests : CoverageTestBase
{
    [TestMethod]
    public void Serializable_Transaction_CommitsAndIsVisible()
    {
        using var context = CreateContext();
        using (var tx = context.Database.BeginTransaction(IsolationLevel.Serializable))
        {
            context.Students.Add(new Student { Name = "serializable" });
            context.SaveChanges();
            tx.Commit();
        }

        using var verifier = CreateContext();
        Assert.AreEqual("serializable", verifier.Students.Single().Name);
    }

    [TestMethod]
    public void RawSql_InsideTransaction_IsRolledBackWithEfWrites()
    {
        using var context = CreateContext();
        using (var tx = context.Database.BeginTransaction())
        {
            context.Students.Add(new Student { Name = "ef" });
            context.SaveChanges();
            context.Database.ExecuteSqlRaw("INSERT INTO Students (Name) VALUES ('raw')");
            tx.Rollback();
        }

        using var verifier = CreateContext();
        Assert.AreEqual(0, verifier.Students.Count());
    }

    [TestMethod]
    public void CompositeForeignKeyViolation_RollsBackEarlierWritesInTheSameTransaction()
    {
        using var context = CreateContext();
        using (var tx = context.Database.BeginTransaction())
        {
            context.Students.Add(new Student { Id = 1, Name = "s" });
            context.Courses.Add(new Course { Code = "PHYS" });
            context.SaveChanges();
            context.Grades.Add(new Grade { StudentId = 1, CourseCode = "PHYS", Score = 10 }); // no enrollment
            Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());
            tx.Rollback();
        }

        using var verifier = CreateContext();
        Assert.AreEqual(0, verifier.Students.Count());
        Assert.AreEqual(0, verifier.Courses.Count());
    }

    [TestMethod]
    public void CheckConstraintViolation_RollsBackTheWholeTransaction()
    {
        using var context = CreateContext();
        using (var tx = context.Database.BeginTransaction())
        {
            context.Students.Add(new Student { Id = 1, Name = "s" });
            context.Courses.Add(new Course { Code = "ART" });
            context.SaveChanges();
            context.Enrollments.Add(new Enrollment { StudentId = 1, CourseCode = "ART" });
            context.SaveChanges();
            context.Grades.Add(new Grade { StudentId = 1, CourseCode = "ART", Score = 500 });
            Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());
            tx.Rollback();
        }

        using var verifier = CreateContext();
        Assert.AreEqual(0, verifier.Enrollments.Count());
    }

    [TestMethod]
    public void CommittedTransaction_KeepsForeignKeyRelationsValid()
    {
        using (var context = CreateContext())
        using (var tx = context.Database.BeginTransaction())
        {
            context.Students.Add(new Student { Id = 9, Name = "s" });
            context.Courses.Add(new Course { Code = "CHEM" });
            context.SaveChanges();
            context.Enrollments.Add(new Enrollment { StudentId = 9, CourseCode = "CHEM" });
            context.SaveChanges();
            tx.Commit();
        }

        using var verifier = CreateContext();
        Assert.AreEqual(0, Pragma(verifier, "PRAGMA foreign_key_check").Count);
        Assert.AreEqual(1, verifier.Enrollments.Count());
    }

    [TestMethod]
    public void RolledBackDelete_RestoresCascadedChildren()
    {
        using (var seed = CreateContext())
        {
            seed.Students.Add(new Student { Id = 3, Name = "s" });
            seed.Courses.Add(new Course { Code = "ENG" });
            seed.SaveChanges();
            seed.Enrollments.Add(new Enrollment { StudentId = 3, CourseCode = "ENG" });
            seed.SaveChanges();
        }

        using (var context = CreateContext())
        using (var tx = context.Database.BeginTransaction())
        {
            context.Students.Remove(context.Students.Single());
            context.SaveChanges();
            Assert.AreEqual(0, context.Enrollments.Count());
            tx.Rollback();
        }

        using var verifier = CreateContext();
        Assert.AreEqual(1, verifier.Students.Count());
        Assert.AreEqual(1, verifier.Enrollments.Count());
    }

    [TestMethod]
    public void TransactionUsedAfterCommit_CannotBeReused()
    {
        using var context = CreateContext();
        var tx = context.Database.BeginTransaction();
        context.Students.Add(new Student { Name = "once" });
        context.SaveChanges();
        tx.Commit();

        Assert.ThrowsExactly<InvalidOperationException>(() => tx.Commit());
    }

    [TestMethod]
    public void Savepoints_NestedInAForeignKeyContext_RollBackOnlyTheFailingPart()
    {
        using var context = CreateContext();
        using var tx = context.Database.BeginTransaction();
        context.Students.Add(new Student { Id = 1, Name = "s" });
        context.Courses.Add(new Course { Code = "GEO" });
        context.SaveChanges();

        tx.CreateSavepoint("before-enrollment");
        context.Enrollments.Add(new Enrollment { StudentId = 1, CourseCode = "MISSING" });
        Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());
        tx.RollbackToSavepoint("before-enrollment");
        context.ChangeTracker.Clear();

        context.Enrollments.Add(new Enrollment { StudentId = 1, CourseCode = "GEO" });
        context.SaveChanges();
        tx.Commit();

        using var verifier = CreateContext();
        Assert.AreEqual(1, verifier.Enrollments.Count());
        Assert.AreEqual(1, verifier.Students.Count());
    }
}
