using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Every CLR type EF Core maps, written and read back in every emulated dialect.</summary>
[TestClass]
public class DataTypeMatrixTests : RelationalInMemoryTestBase
{
    public enum Colour { Red = 1, Green = 2 }

    public sealed class Typed
    {
        public int Id { get; set; }
        public int I32 { get; set; }
        public uint U32 { get; set; }
        public long I64 { get; set; }
        public ulong U64 { get; set; }
        public short I16 { get; set; }
        public byte U8 { get; set; }
        public sbyte I8 { get; set; }
        public bool Flag { get; set; }
        public double Dbl { get; set; }
        public float Sgl { get; set; }
        public decimal Dec { get; set; }
        public string Txt { get; set; } = string.Empty;
        public char Ch { get; set; }
        public byte[] Bin { get; set; } = [];
        public Guid Uid { get; set; }
        public DateTime Dt { get; set; }
        public DateTimeOffset Dto { get; set; }
        public TimeSpan Ts { get; set; }
        public DateOnly DOnly { get; set; }
        public TimeOnly TOnly { get; set; }
        public Colour Col { get; set; }
    }

    private sealed class TypedContext(DbContextOptions<TypedContext> options) : DbContext(options)
    {
        public DbSet<Typed> Rows => Set<Typed>();
    }

    private static readonly RelationalInMemoryCompatibility[] Dialects = Enum.GetValues<RelationalInMemoryCompatibility>();

    [TestMethod]
    public void EveryCommonClrType_RoundTrips_InEveryDialect()
    {
        var failures = new List<string>();
        foreach (var dialect in Dialects)
        {
            var name = $"{DatabaseName}-{dialect}";
            try
            {
                using var context = new TypedContext(new DbContextOptionsBuilder<TypedContext>()
                    .UseRelationalInMemory(name, true, dialect).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
                context.Database.EnsureCreated();
                var value = new Typed
                {
                    I32 = int.MaxValue, U32 = uint.MaxValue, I64 = long.MinValue, U64 = ulong.MaxValue,
                    I16 = short.MinValue, U8 = byte.MaxValue, I8 = sbyte.MinValue, Flag = true,
                    Dbl = 1.5, Sgl = 2.5f, Dec = 12345.67m, Txt = "a'b", Ch = 'x',
                    Bin = [1, 2, 3], Uid = Guid.NewGuid(),
                    Dt = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Unspecified),
                    Dto = new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.Zero),
                    Ts = new TimeSpan(1, 2, 3), DOnly = new DateOnly(2024, 5, 6), TOnly = new TimeOnly(7, 8, 9),
                    Col = Colour.Green,
                };
                context.Rows.Add(value);
                context.SaveChanges();
                context.ChangeTracker.Clear();
                var back = context.Rows.Single();
                var mismatches = new List<string>();
                void Check<T>(string column, T expected, T actual)
                {
                    if (!Equals(expected, actual)) mismatches.Add($"{column}: {actual} != {expected}");
                }
                Check("I32", value.I32, back.I32); Check("U32", value.U32, back.U32);
                Check("I64", value.I64, back.I64); Check("U64", value.U64, back.U64);
                Check("I16", value.I16, back.I16); Check("U8", value.U8, back.U8);
                Check("I8", value.I8, back.I8); Check("Flag", value.Flag, back.Flag);
                Check("Dbl", value.Dbl, back.Dbl); Check("Sgl", value.Sgl, back.Sgl);
                Check("Dec", value.Dec, back.Dec); Check("Txt", value.Txt, back.Txt);
                Check("Ch", value.Ch, back.Ch); Check("Bin", Convert.ToBase64String(value.Bin), Convert.ToBase64String(back.Bin));
                Check("Uid", value.Uid, back.Uid); Check("Dt", value.Dt, back.Dt);
                Check("Dto", value.Dto, back.Dto); Check("Ts", value.Ts, back.Ts);
                Check("DOnly", value.DOnly, back.DOnly); Check("TOnly", value.TOnly, back.TOnly);
                Check("Col", value.Col, back.Col);
                if (mismatches.Count > 0) failures.Add($"{dialect}: {string.Join("; ", mismatches)}");
            }
            catch (Exception exception)
            {
                failures.Add($"{dialect}: {exception.GetType().Name}: {(exception.InnerException ?? exception).Message}");
            }
            finally
            {
                RelationalInMemoryDatabase.Drop(name);
            }
        }

        Assert.AreEqual(0, failures.Count, "\n" + string.Join("\n", failures));
    }
}
