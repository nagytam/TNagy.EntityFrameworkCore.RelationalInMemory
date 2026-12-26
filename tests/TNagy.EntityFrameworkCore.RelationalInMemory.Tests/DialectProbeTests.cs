using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Runs everyday EF Core LINQ patterns against every emulated dialect. Each pattern is an independent step, so one
/// dialect's failure does not hide the others, and the test reports every failing (dialect, step) pair at once.
/// </summary>
[TestClass]
public sealed class DialectProbeTests
{
    public sealed class ProbeCustomer
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Email { get; set; }
        public bool IsActive { get; set; }
        public decimal Balance { get; set; }
        public DateTime Created { get; set; }
        public Guid Code { get; set; }
        public List<ProbeOrder> Orders { get; set; } = [];
    }

    public sealed class ProbeOrder
    {
        public int Id { get; set; }
        public int CustomerId { get; set; }
        public ProbeCustomer Customer { get; set; } = null!;
        public decimal Total { get; set; }
        public string Status { get; set; } = string.Empty;
    }

    public sealed class ProbeContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<ProbeCustomer> Customers => Set<ProbeCustomer>();
        public DbSet<ProbeOrder> Orders => Set<ProbeOrder>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<ProbeCustomer>(entity =>
            {
                entity.HasKey(c => c.Id);
                entity.Property(c => c.Name).HasMaxLength(100).IsRequired();
                entity.Property(c => c.Email).HasMaxLength(200);
                entity.Property(c => c.Balance).HasPrecision(18, 2);
                entity.HasIndex(c => c.Code).IsUnique();
            });

            modelBuilder.Entity<ProbeOrder>(entity =>
            {
                entity.HasKey(o => o.Id);
                entity.Property(o => o.Total).HasPrecision(18, 2);
                entity.Property(o => o.Status).HasMaxLength(20);
                entity.HasOne(o => o.Customer).WithMany(c => c.Orders).HasForeignKey(o => o.CustomerId);
            });
        }
    }

    private static readonly RelationalInMemoryCompatibility[] Dialects = Enum.GetValues<RelationalInMemoryCompatibility>();

    /// <summary>
    /// Dialects that declare primary, unique and foreign keys without enforcing them (see the remarks in
    /// <see cref="RelationalInMemoryCompatibility"/>). A duplicate key or an orphan row is accepted there.
    /// </summary>
    private static readonly HashSet<RelationalInMemoryCompatibility> NonEnforcingKeys =
    [
        RelationalInMemoryCompatibility.Redshift,
        RelationalInMemoryCompatibility.Snowflake,
        RelationalInMemoryCompatibility.Databricks,
        RelationalInMemoryCompatibility.AzureSynapse,
        RelationalInMemoryCompatibility.Doris,
    ];

    /// <summary>Dialects that store a sized text column without rejecting longer values.</summary>
    private static readonly HashSet<RelationalInMemoryCompatibility> IgnoringTextLength =
    [
        RelationalInMemoryCompatibility.Sqlite,
        RelationalInMemoryCompatibility.DuckDb,
    ];

    private static readonly Guid CodeOne = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid CodeTwo = new("22222222-2222-2222-2222-222222222222");

    [TestMethod]
    public void EveryDialect_RunsCommonEfCorePatterns()
    {
        var failures = new List<string>();

        foreach (var dialect in Dialects)
        {
            var databaseName = $"probe-{dialect}-{Guid.NewGuid():N}";
            try
            {
                RunDialect(dialect, databaseName, failures);
            }
            finally
            {
                RelationalInMemoryDatabase.Drop(databaseName);
            }
        }

        Assert.AreEqual(0, failures.Count, "Failing (dialect, step) pairs:\n" + string.Join("\n", failures));
    }

    private static void RunDialect(RelationalInMemoryCompatibility dialect, string databaseName, List<string> failures)
    {
        var options = new DbContextOptionsBuilder<ProbeContext>()
            .UseRelationalInMemory(databaseName, compatibility: dialect).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

        using (var setup = new ProbeContext(options))
        {
            Step(dialect, "EnsureCreated", failures, () => setup.Database.EnsureCreated());
        }

        using var context = new ProbeContext(options);

        Step(dialect, "Insert with generated keys", failures, () =>
        {
            context.Customers.AddRange(
                new ProbeCustomer { Name = "Alice", Email = "alice@example.com", IsActive = true, Balance = 10.50m, Created = new DateTime(2024, 1, 15, 9, 30, 0), Code = CodeOne },
                new ProbeCustomer { Name = "Bob", Email = null, IsActive = false, Balance = 0m, Created = new DateTime(2024, 6, 1), Code = CodeTwo },
                new ProbeCustomer { Name = "Carol_%", Email = "carol@example.com", IsActive = true, Balance = 99.99m, Created = new DateTime(2023, 3, 3), Code = Guid.NewGuid() });
            context.SaveChanges();
        });

        Step(dialect, "Insert order referencing generated key", failures, () =>
        {
            var alice = context.Customers.Single(c => c.Name == "Alice");
            context.Orders.Add(new ProbeOrder { CustomerId = alice.Id, Total = 42.00m, Status = "open" });
            context.Orders.Add(new ProbeOrder { CustomerId = alice.Id, Total = 7.25m, Status = "paid" });
            context.SaveChanges();
        });

        Step(dialect, "Filter by bool", failures, () =>
            Assert.AreEqual(2, context.Customers.Count(c => c.IsActive)));

        Step(dialect, "Filter by Guid", failures, () =>
            Assert.AreEqual("Alice", context.Customers.Single(c => c.Code == CodeOne).Name));

        Step(dialect, "Filter by DateTime range", failures, () =>
            Assert.AreEqual(2, context.Customers.Count(c => c.Created >= new DateTime(2024, 1, 1))));

        Step(dialect, "Contains translates to LIKE", failures, () =>
            Assert.AreEqual(1, context.Customers.Count(c => c.Name.Contains("ob"))));

        Step(dialect, "Contains escapes wildcard characters", failures, () =>
            Assert.AreEqual(1, context.Customers.Count(c => c.Name.Contains("_%"))));

        Step(dialect, "StartsWith and EndsWith", failures, () =>
        {
            Assert.AreEqual(1, context.Customers.Count(c => c.Name.StartsWith("Al")));
            Assert.AreEqual(1, context.Customers.Count(c => c.Email!.EndsWith("example.com") && c.Name == "Alice"));
        });

        Step(dialect, "Null checks", failures, () =>
            Assert.AreEqual("Bob", context.Customers.Single(c => c.Email == null).Name));

        Step(dialect, "Decimal sum and comparison", failures, () =>
        {
            Assert.AreEqual(110.49m, context.Customers.Sum(c => c.Balance));
            Assert.AreEqual(2, context.Customers.Count(c => c.Balance > 5m));
        });

        Step(dialect, "Order by with Skip and Take", failures, () =>
        {
            var names = context.Customers.OrderBy(c => c.Name).Skip(1).Take(1).Select(c => c.Name).ToList();
            CollectionAssert.AreEqual(new[] { "Bob" }, names);
        });

        Step(dialect, "Order by decimal descending", failures, () =>
            Assert.AreEqual("Carol_%", context.Customers.OrderByDescending(c => c.Balance).Select(c => c.Name).First()));

        Step(dialect, "Join and project", failures, () =>
        {
            var rows = context.Orders
                .Where(o => o.Customer.IsActive)
                .Select(o => new { o.Customer.Name, o.Total })
                .OrderBy(x => x.Total)
                .ToList();
            Assert.AreEqual(2, rows.Count);
            Assert.AreEqual("Alice", rows[0].Name);
        });

        Step(dialect, "Include navigation", failures, () =>
        {
            var alice = context.Customers.Include(c => c.Orders).Single(c => c.Name == "Alice");
            Assert.AreEqual(2, alice.Orders.Count);
        });

        Step(dialect, "Group by with aggregate", failures, () =>
        {
            var totals = context.Orders
                .GroupBy(o => o.CustomerId)
                .Select(g => new { g.Key, Sum = g.Sum(o => o.Total), Count = g.Count() })
                .ToList();
            Assert.AreEqual(1, totals.Count);
            Assert.AreEqual(49.25m, totals[0].Sum);
            Assert.AreEqual(2, totals[0].Count);
        });

        Step(dialect, "Any and All", failures, () =>
        {
            Assert.IsTrue(context.Customers.Any(c => c.Orders.Any(o => o.Status == "paid")));
            Assert.IsFalse(context.Customers.All(c => c.IsActive));
        });

        Step(dialect, "Contains over a list (IN)", failures, () =>
        {
            var ids = new[] { "Alice", "Bob" };
            Assert.AreEqual(2, context.Customers.Count(c => ids.Contains(c.Name)));
        });

        Step(dialect, "String functions", failures, () =>
        {
            Assert.AreEqual("ALICE", context.Customers.Where(c => c.Name == "Alice").Select(c => c.Name.ToUpper()).Single());
            Assert.AreEqual(5, context.Customers.Where(c => c.Name == "Alice").Select(c => c.Name.Length).Single());
        });

        Step(dialect, "Math functions", failures, () =>
            Assert.AreEqual(11m, context.Customers.Where(c => c.Name == "Alice").Select(c => Math.Ceiling(c.Balance)).Single()));

        Step(dialect, "Distinct", failures, () =>
            Assert.AreEqual(2, context.Customers.Select(c => c.IsActive).Distinct().Count()));

        Step(dialect, "Update through change tracking", failures, () =>
        {
            var bob = context.Customers.Single(c => c.Name == "Bob");
            bob.IsActive = true;
            bob.Email = "bob@example.com";
            context.SaveChanges();
            Assert.AreEqual(3, context.Customers.Count(c => c.IsActive));
        });

        Step(dialect, "ExecuteUpdate", failures, () =>
        {
            var changed = context.Customers.Where(c => c.Balance == 0m).ExecuteUpdate(s => s.SetProperty(c => c.Balance, 1m));
            Assert.AreEqual(1, changed);
        });

        Step(dialect, "ExecuteDelete", failures, () =>
        {
            var deleted = context.Orders.Where(o => o.Status == "paid").ExecuteDelete();
            Assert.AreEqual(1, deleted);
        });

        Step(dialect, "Rollback leaves no change", failures, () =>
        {
            using var transaction = context.Database.BeginTransaction();
            context.Customers.Add(new ProbeCustomer { Name = "Dave", Created = DateTime.UnixEpoch, Code = Guid.NewGuid() });
            context.SaveChanges();
            transaction.Rollback();
            Assert.IsFalse(context.Customers.Any(c => c.Name == "Dave"));
        });

        Step(dialect, "Foreign key violation is a DbUpdateException", failures, () =>
        {
            context.Orders.Add(new ProbeOrder { CustomerId = 999_999, Total = 1m, Status = "bad" });
            if (NonEnforcingKeys.Contains(dialect))
            {
                context.SaveChanges();
                context.ChangeTracker.Clear();
                return;
            }

            var ex = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());
            Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, ErrorCodeOf(ex));
            context.ChangeTracker.Clear();
        });

        Step(dialect, "Duplicate unique key is a DbUpdateException", failures, () =>
        {
            context.Customers.Add(new ProbeCustomer { Name = "Eve", Created = DateTime.UnixEpoch, Code = CodeOne });
            if (NonEnforcingKeys.Contains(dialect))
            {
                context.SaveChanges();
                context.ChangeTracker.Clear();
                return;
            }

            var ex = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());
            Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, ErrorCodeOf(ex));
            context.ChangeTracker.Clear();
        });

        Step(dialect, "Over-long value is rejected only in sized dialects", failures, () =>
        {
            context.Customers.Add(new ProbeCustomer { Name = new string('x', 101), Created = DateTime.UnixEpoch, Code = Guid.NewGuid() });
            if (IgnoringTextLength.Contains(dialect))
            {
                context.SaveChanges();
            }
            else
            {
                var ex = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());
                Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, ErrorCodeOf(ex));
            }
            context.ChangeTracker.Clear();
        });
    }

    /// <summary>Runs one step and records its failure instead of stopping the dialect.</summary>
    private static void Step(RelationalInMemoryCompatibility dialect, string name, List<string> failures, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            failures.Add($"  {dialect} / {name}: {ex.GetType().Name}: {ex.Message.ReplaceLineEndings(" ")}");
        }
    }

    private static RelationalInMemoryErrorCode? ErrorCodeOf(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is RelationalInMemoryException engine)
            {
                return engine.Code;
            }
        }

        return null;
    }
}
