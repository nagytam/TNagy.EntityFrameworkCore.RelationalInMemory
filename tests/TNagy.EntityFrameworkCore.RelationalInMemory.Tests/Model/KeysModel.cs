using Microsoft.EntityFrameworkCore;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

/// <summary>A principal keyed by a string primary key, with an alternate key on <see cref="Name"/>.</summary>
public class Region
{
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public List<Ticket> Tickets { get; set; } = [];
}

/// <summary>Primary key is composite: (<see cref="WarehouseCode"/>, <see cref="ShelfNumber"/>).</summary>
public class Shelf
{
    public string WarehouseCode { get; set; } = string.Empty;
    public int ShelfNumber { get; set; }
    public List<Bin> Bins { get; set; } = [];
}

/// <summary>Composite foreign key to <see cref="Shelf"/>. Deleting the shelf cascades to its bins.</summary>
public class Bin
{
    public int Id { get; set; }
    public string ShelfWarehouseCode { get; set; } = string.Empty;
    public int ShelfNumber { get; set; }
    public string Label { get; set; } = string.Empty;
    public Shelf? Shelf { get; set; }
}

/// <summary>Self-referencing foreign key (<see cref="ManagerId"/>) and a filtered unique index on <see cref="Email"/>.</summary>
public class Employee
{
    public int Id { get; set; }
    public string Email { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public int? ManagerId { get; set; }
    public Employee? Manager { get; set; }
    public List<Employee> Reports { get; set; } = [];
}

/// <summary>Foreign key to the alternate key <see cref="Region.Name"/> rather than to the primary key.</summary>
public class Ticket
{
    public int Id { get; set; }
    public string Status { get; set; } = string.Empty;
    public string RegionName { get; set; } = string.Empty;
    public Region? Region { get; set; }
}

public class KeysDbContext(DbContextOptions<KeysDbContext> options) : DbContext(options)
{
    public DbSet<Region> Regions => Set<Region>();
    public DbSet<Shelf> Shelves => Set<Shelf>();
    public DbSet<Bin> Bins => Set<Bin>();
    public DbSet<Employee> Employees => Set<Employee>();
    public DbSet<Ticket> Tickets => Set<Ticket>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Region>(entity =>
        {
            entity.HasKey(r => r.Code);
            entity.HasAlternateKey(r => r.Name);
            entity.Property(r => r.Name).IsRequired();
        });

        modelBuilder.Entity<Shelf>(entity =>
        {
            entity.HasKey(s => new { s.WarehouseCode, s.ShelfNumber });
        });

        modelBuilder.Entity<Bin>(entity =>
        {
            entity.HasOne(b => b.Shelf)
                .WithMany(s => s.Bins)
                .HasForeignKey(b => new { b.ShelfWarehouseCode, b.ShelfNumber })
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(b => new { b.ShelfWarehouseCode, b.ShelfNumber, b.Label }).IsUnique();
        });

        modelBuilder.Entity<Employee>(entity =>
        {
            entity.Property(e => e.Email).IsRequired();
            entity.HasOne(e => e.Manager)
                .WithMany(e => e.Reports)
                .HasForeignKey(e => e.ManagerId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasIndex(e => e.Email)
                .IsUnique()
                .HasFilter("\"IsActive\" = 1");
        });

        modelBuilder.Entity<Ticket>(entity =>
        {
            entity.HasIndex(t => t.Status);
            entity.HasOne(t => t.Region)
                .WithMany(r => r.Tickets)
                .HasForeignKey(t => t.RegionName)
                .HasPrincipalKey(r => r.Name)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
