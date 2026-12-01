using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using WellSpent.Infrastructure;
using WellSpent.Infrastructure.Persistence.CompiledModel;

namespace WellSpent.Infrastructure.Tests.Persistence;

/// <summary>
/// The compiled EF model is generated code that replaces the model EF would build from the entity configurations.
/// If an entity or its mapping changes and the model isn't regenerated, queries run against the old shape. This fails
/// until `make ef-model` has been run.
/// </summary>
public sealed class CompiledModelTests
{
    [Fact]
    public void CompiledModel_MatchesTheModelBuiltFromTheEntityConfigurations()
    {
        using var context = new WellSpentDbContext(new DbContextOptionsBuilder<WellSpentDbContext>().UseNpgsql("Host=localhost;Database=design_time_only").Options);
        // The design-time model is the one built from OnModelCreating, ignoring any compiled model.
        var built = Describe(context.GetService<IDesignTimeModel>().Model);
        var compiled = Describe(WellSpentDbContextModel.Instance);

        Assert.Equal(built, compiled);
    }

    private static string Describe(IReadOnlyModel model)
    {
        var lines = new List<string>();
        foreach (var entity in model.GetEntityTypes().OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            lines.Add($"entity {entity.Name} {Annotations(entity)}");
            foreach (var property in entity.GetProperties().OrderBy(p => p.Name, StringComparer.Ordinal))
                lines.Add($"  prop {property.Name} {property.ClrType} null={property.IsNullable} max={property.GetMaxLength()} {Annotations(property)}");
            foreach (var key in entity.GetKeys().OrderBy(k => string.Join(",", k.Properties.Select(p => p.Name)), StringComparer.Ordinal))
                lines.Add($"  key {string.Join(",", key.Properties.Select(p => p.Name))} primary={entity.FindPrimaryKey() == key}");
            foreach (var fk in entity.GetForeignKeys().OrderBy(f => string.Join(",", f.Properties.Select(p => p.Name)), StringComparer.Ordinal))
                lines.Add($"  fk {string.Join(",", fk.Properties.Select(p => p.Name))} -> {fk.PrincipalEntityType.Name} delete={fk.DeleteBehavior} required={fk.IsRequired}");
            foreach (var index in entity.GetIndexes().OrderBy(i => string.Join(",", i.Properties.Select(p => p.Name)), StringComparer.Ordinal))
                lines.Add($"  index {string.Join(",", index.Properties.Select(p => p.Name))} unique={index.IsUnique} {Annotations(index)}");
        }
        return string.Join("\n", lines);
    }

    /// <summary>The annotations that decide what SQL is written and read. The compiled model also records defaults and convention bookkeeping that a built model leaves out, so everything else is ignored.</summary>
    private static readonly HashSet<string> Meaningful = new(StringComparer.Ordinal)
    {
        "Relational:TableName", "Relational:Schema", "Relational:ColumnName", "Relational:ColumnType", "Relational:DefaultValueSql",
        "Relational:DefaultValue", "Relational:ComputedColumnSql", "Relational:Name", "Relational:Filter", "Relational:IsFixedLength",
        "Relational:Collation", "Npgsql:IndexMethod", "Npgsql:IndexInclude", "Npgsql:NullsDistinct",
    };

    private static string Annotations(IReadOnlyAnnotatable annotatable) =>
        string.Join(";", annotatable.GetAnnotations()
            .Where(a => Meaningful.Contains(a.Name) && a.Value is not (null or ""))
            .OrderBy(a => a.Name, StringComparer.Ordinal)
            .Select(a => $"{a.Name}={a.Value}"));
}
