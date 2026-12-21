using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Metadata;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Migrations;

/// <summary>A small model used by the migration tests. Its schema is built by the migrations, not by EnsureCreated.</summary>
public class WidgetContext(DbContextOptions<WidgetContext> options) : DbContext(options)
{
    public DbSet<Maker> Makers => Set<Maker>();
    public DbSet<Widget> Widgets => Set<Widget>();
}

public class Maker
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
}

public class Widget
{
    public int Id { get; set; }
    public string Sku { get; set; } = string.Empty;
    public int MakerId { get; set; }
    public int? Price { get; set; }
    public Maker? Maker { get; set; }
}

[DbContext(typeof(WidgetContext))]
[Migration("20260101000000_CreateMakers")]
public class CreateMakers : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Makers",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false),
                Name = table.Column<string>(type: "text", nullable: false),
            },
            constraints: table => table.PrimaryKey("PK_Makers", x => x.Id));
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "Makers");
}

[DbContext(typeof(WidgetContext))]
[Migration("20260102000000_CreateWidgets")]
public class CreateWidgets : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Widgets",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false),
                Code = table.Column<string>(type: "text", nullable: false),
                MakerId = table.Column<int>(type: "integer", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Widgets", x => x.Id);
                table.ForeignKey("FK_Widgets_Makers_MakerId", x => x.MakerId, "Makers", "Id", onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(name: "IX_Widgets_Code", table: "Widgets", column: "Code", unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "Widgets");
    }
}

[DbContext(typeof(WidgetContext))]
[Migration("20260103000000_AddPrice")]
public class AddPrice : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(name: "Price", table: "Widgets", type: "integer", nullable: true);
        migrationBuilder.RenameColumn(name: "Code", table: "Widgets", newName: "Sku");
        migrationBuilder.InsertData(
            table: "Makers",
            columns: ["Id", "Name"],
            columnTypes: ["integer", "text"],
            values: new object[,] { { 1, "Acme" } });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "Price", table: "Widgets");
        migrationBuilder.RenameColumn(name: "Sku", table: "Widgets", newName: "Code");
    }
}
