using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Migrations;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class MigrationTests : RelationalInMemoryTestBase
{
    private DbContextOptions<WidgetContext> Options(RelationalInMemoryCompatibility compatibility = RelationalInMemoryCompatibility.PostgreSql) =>
        new DbContextOptionsBuilder<WidgetContext>()
            .UseRelationalInMemory(DatabaseName, true, compatibility).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .RecordStatements()
            .Options;

    [TestMethod]
    public void Migrate_AppliesEveryMigrationInOrder()
    {
        using var context = new WidgetContext(Options());

        context.Database.Migrate();

        Assert.AreEqual(0, context.Database.GetPendingMigrations().Count());
        var applied = context.Database.GetAppliedMigrations().ToList();
        CollectionAssert.AreEqual(
            new[] { "20260101000000_CreateMakers", "20260102000000_CreateWidgets", "20260103000000_AddPrice" },
            applied);
        Assert.AreEqual(1, context.Makers.Count());
    }

    [TestMethod]
    public void Migrate_TwiceAppliesNothingTheSecondTime()
    {
        var options = Options();
        using (var first = new WidgetContext(options)) first.Database.Migrate();

        using var second = new WidgetContext(options);
        second.Database.Migrate();

        Assert.AreEqual(3, second.Database.GetAppliedMigrations().Count());
    }

    [TestMethod]
    public void Migrate_EnforcesTheMigratedSchema()
    {
        using var context = new WidgetContext(Options());
        context.Database.Migrate();

        // The foreign key and the unique index created by the migrations are enforced.
        context.Widgets.Add(new Widget { Id = 1, Sku = "A", MakerId = 99 });
        Assert.ThrowsExactly<Microsoft.EntityFrameworkCore.DbUpdateException>(() => context.SaveChanges());
        context.ChangeTracker.Clear();

        context.Widgets.Add(new Widget { Id = 1, Sku = "A", MakerId = 1 });
        context.SaveChanges();
        context.ChangeTracker.Clear();
        context.Widgets.Add(new Widget { Id = 2, Sku = "A", MakerId = 1 });
        Assert.ThrowsExactly<Microsoft.EntityFrameworkCore.DbUpdateException>(() => context.SaveChanges());
    }

    [TestMethod]
    public void Migrate_RecordsTheSqlItRan()
    {
        var options = Options();
        var recorder = options.FindExtension<RelationalInMemoryOptionsExtension>()!.Recorder!;
        using var context = new WidgetContext(options);

        context.Database.Migrate();

        Assert.IsTrue(recorder.Where("CREATE TABLE \"Widgets\"").Count == 1);
        Assert.IsTrue(recorder.Where("ALTER TABLE \"Widgets\" ADD").Count == 1);
    }

    [TestMethod]
    public void Migrate_Down_RollsBackToAnEarlierMigration()
    {
        using var context = new WidgetContext(Options());
        context.Database.Migrate();

        var migrator = ((IInfrastructure<IServiceProvider>)context.Database).Instance.GetRequiredService<IMigrator>();
        migrator.Migrate("20260101000000_CreateMakers");

        CollectionAssert.AreEqual(new[] { "20260101000000_CreateMakers" }, context.Database.GetAppliedMigrations().ToList());
    }
}
