using Microsoft.EntityFrameworkCore;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

// A richer model for database-feature coverage: composite and string keys, alternate keys,
// self-referencing and composite foreign keys, unique, composite and nullable indices.

public class Student
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Email { get; set; }
}

public class Course
{
    public string Code { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
}

public class Enrollment
{
    public int StudentId { get; set; }
    public string CourseCode { get; set; } = string.Empty;
    public Student? Student { get; set; }
    public Course? Course { get; set; }
}

public class Grade
{
    public int Id { get; set; }
    public int StudentId { get; set; }
    public string CourseCode { get; set; } = string.Empty;
    public int Score { get; set; }
}

public class StaffMember
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int? ManagerId { get; set; }
    public StaffMember? Manager { get; set; }
}

public class Account
{
    public int Id { get; set; }
    /// <summary>Alternate key: unique, but not the primary key.</summary>
    public string Code { get; set; } = string.Empty;
}

public class Invoice
{
    public int Id { get; set; }
    public string AccountCode { get; set; } = string.Empty;
    public Account? Account { get; set; }
}

public class Seat
{
    public int Id { get; set; }
    public int Row { get; set; }
    public int Number { get; set; }
}

public class CoverageDbContext(DbContextOptions<CoverageDbContext> options) : DbContext(options)
{
    public DbSet<Student> Students => Set<Student>();
    public DbSet<Course> Courses => Set<Course>();
    public DbSet<Enrollment> Enrollments => Set<Enrollment>();
    public DbSet<Grade> Grades => Set<Grade>();
    public DbSet<StaffMember> Employees => Set<StaffMember>();
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<Seat> Seats => Set<Seat>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Student>(e =>
        {
            e.Property(s => s.Name).IsRequired();
            e.HasIndex(s => s.Email).IsUnique(); // nullable unique index
        });

        modelBuilder.Entity<Course>(e =>
        {
            e.HasKey(c => c.Code); // string primary key
        });

        modelBuilder.Entity<Enrollment>(e =>
        {
            e.HasKey(x => new { x.StudentId, x.CourseCode }); // composite primary key
            e.HasOne(x => x.Student).WithMany().HasForeignKey(x => x.StudentId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Course).WithMany().HasForeignKey(x => x.CourseCode).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Grade>(e =>
        {
            // Composite foreign key to the composite primary key of Enrollment.
            e.HasOne<Enrollment>().WithMany()
                .HasForeignKey(g => new { g.StudentId, g.CourseCode })
                .OnDelete(DeleteBehavior.Cascade);
            e.ToTable(t => t.HasCheckConstraint("CK_Grades_Score", "\"Score\" BETWEEN 0 AND 100"));
        });

        modelBuilder.Entity<StaffMember>(e =>
        {
            // Self-referencing foreign key.
            e.HasOne(x => x.Manager).WithMany().HasForeignKey(x => x.ManagerId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<Account>(e =>
        {
            e.HasIndex(a => a.Code).IsUnique(); // alternate key
        });

        modelBuilder.Entity<Invoice>(e =>
        {
            // Foreign key to an alternate key rather than the primary key.
            e.HasOne(i => i.Account).WithMany().HasPrincipalKey(a => a.Code).HasForeignKey(i => i.AccountCode)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Seat>(e =>
        {
            e.HasIndex(s => new { s.Row, s.Number }).IsUnique(); // composite unique index
            e.HasIndex(s => s.Row);                              // non-unique index
        });
    }
}
