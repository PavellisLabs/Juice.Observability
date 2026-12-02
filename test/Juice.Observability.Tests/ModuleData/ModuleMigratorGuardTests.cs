using Juice.Observability.Api.Modules.ModuleData;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Juice.Observability.Tests.ModuleData
{
    /// <summary>The migration guard on its own (no database): what a module's adoption migration and its later ones may do to an adopted table.</summary>
    [Trait("Milestone", "C2-M2")]
    public sealed class ModuleMigratorGuardTests
    {
        private static readonly ModuleDataRegistration Registration = new("guard-mod", typeof(object), "guard_mod",
            [new AdoptedTable("public", "slos"), new AdoptedTable("public", "slo_versions")], (_, _) => throw new NotSupportedException());

        private sealed class Ops(Action<MigrationBuilder> up) : Migration
        {
            protected override void Up(MigrationBuilder migrationBuilder) => up(migrationBuilder);
        }

        private static void Guard(Action<MigrationBuilder> up, bool adoption, string id = "20261201000000_Step")
            => ModuleMigrator.Guard(Registration, new Ops(up), id, adoption);

        private static void CreateSlos(MigrationBuilder b)
            => b.CreateTable(name: "slos", schema: "public", columns: t => new { Id = t.Column<Guid>(nullable: false) }, constraints: t => t.PrimaryKey("pk_slos", x => x.Id));

        public static TheoryData<string> AdditiveOnAdopted => new()
        {
            "index", "unique", "check", "foreign-key", "primary-key",
        };

        private static void Additive(MigrationBuilder b, string kind)
        {
            switch (kind)
            {
                case "index": b.CreateIndex("ix_slos_key", "slos", "key", schema: "public", unique: true); break;
                case "unique": b.AddUniqueConstraint("uq_slos_key", "slos", "key", schema: "public"); break;
                case "check": b.AddCheckConstraint("ck_slos_key", "slos", "key <> ''", schema: "public"); break;
                case "foreign-key": b.AddForeignKey("fk_slos_v", "slos", "id", schema: "public", principalSchema: "public", principalTable: "slo_versions", principalColumn: "id"); break;
                default: b.AddPrimaryKey("pk_slos2", "slos", "id", schema: "public"); break;
            }
        }

        [Theory]
        [MemberData(nameof(AdditiveOnAdopted))]
        public void A_later_migration_may_not_add_index_or_key_to_an_adopted_table(string kind)
        {
            var e = Assert.Throws<ModuleMigrationException>(() => Guard(b => Additive(b, kind), adoption: false, id: "20261201000009_Later"));
            Assert.Contains("20261201000009_Later", e.Message);
            Assert.Contains("public.slos", e.Message);
            Assert.Contains(kind switch
            {
                "index" => "CreateIndexOperation",
                "unique" => "AddUniqueConstraintOperation",
                "check" => "AddCheckConstraintOperation",
                "foreign-key" => "AddForeignKeyOperation",
                _ => "AddPrimaryKeyOperation",
            }, e.Message);
        }

        [Theory]
        [MemberData(nameof(AdditiveOnAdopted))]
        public void The_adoption_migration_may_add_them_to_a_table_it_creates(string kind)
            => Guard(b => { CreateSlos(b); Additive(b, kind); }, adoption: true);

        [Fact]
        public void The_adoption_migration_may_not_add_to_an_adopted_table_it_does_not_create()
            => Assert.Throws<ModuleMigrationException>(() => Guard(b => Additive(b, "index"), adoption: true));

        [Fact]
        public void A_later_migration_may_not_create_an_adopted_table()
            => Assert.Throws<ModuleMigrationException>(() => Guard(CreateSlos, adoption: false));

        [Fact]
        public void The_adoption_migration_may_create_an_adopted_table()
            => Guard(CreateSlos, adoption: true);

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Operations_on_the_modules_own_schema_are_allowed_in_any_migration(bool adoption)
            => Guard(b =>
            {
                b.EnsureSchema("guard_mod");
                b.CreateTable(name: "rows", schema: "guard_mod", columns: t => new { Id = t.Column<Guid>(nullable: false), Name = t.Column<string>(nullable: true) }, constraints: t => t.PrimaryKey("pk_rows", x => x.Id));
                b.CreateIndex("ix_rows_name", "rows", "Name", schema: "guard_mod", unique: true);
                b.AddCheckConstraint("ck_rows", "rows", "\"Name\" <> ''", schema: "guard_mod");
                b.AddColumn<string>("extra", "rows", schema: "guard_mod", nullable: true);
            }, adoption);

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_core_table_is_never_the_modules(bool adoption)
        {
            Assert.Throws<ModuleMigrationException>(() => Guard(b => b.CreateIndex("ix_alerts_x", "alerts", "x", schema: "public"), adoption));
            Assert.Throws<ModuleMigrationException>(() => Guard(b => b.AddColumn<string>("x", "audit_records", schema: "public", nullable: true), adoption));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void An_adopted_table_is_never_dropped_or_altered(bool adoption)
        {
            Assert.Throws<ModuleMigrationException>(() => Guard(b => b.DropTable("slos", "public"), adoption));
            Assert.Throws<ModuleMigrationException>(() => Guard(b => b.AddColumn<string>("x", "slos", schema: "public", nullable: true), adoption));
        }

        [Fact]
        public void The_refusal_in_the_adoption_migration_lists_the_tables_it_creates()
        {
            var e = Assert.Throws<ModuleMigrationException>(() => Guard(b => { CreateSlos(b); b.CreateIndex("ix_v", "slo_versions", "x", schema: "public"); }, adoption: true));
            Assert.Contains("it creates: public.slos", e.Message);
            Assert.Contains("public.slo_versions", e.Message);
        }

        [Fact]
        public void Only_the_lowest_id_is_the_adoption_migration_whatever_the_enumeration_order()
        {
            const string first = "20261130000000_Adopt", second = "20261201000000_Later";
            var migrations = new Dictionary<string, Migration>
            {
                [second] = new Ops(b => Additive(b, "index")),
                [first] = new Ops(b => { CreateSlos(b); Additive(b, "index"); }),
            };
            Assert.Equal(first, ModuleMigrator.AdoptionId(migrations.Keys));

            // Both pending, listed with the later one first: the first is judged as adoption, the second is refused.
            var e = Assert.Throws<ModuleMigrationException>(() => ModuleMigrator.GuardPending(Registration, migrations.Keys, [second, first], id => migrations[id]));
            Assert.Contains(second, e.Message);
            Assert.Contains("only the module's first (adoption) migration", e.Message);

            // Only the second pending (the first applied): still refused, the first is not "the first pending".
            Assert.Throws<ModuleMigrationException>(() => ModuleMigrator.GuardPending(Registration, migrations.Keys, [second], id => migrations[id]));

            // Only the adoption migration pending: allowed.
            ModuleMigrator.GuardPending(Registration, migrations.Keys, [first], id => migrations[id]);
        }
    }
}
