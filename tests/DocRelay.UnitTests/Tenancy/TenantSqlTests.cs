using DocRelay.BuildingBlocks.Infrastructure.Persistence;

namespace DocRelay.UnitTests.Tenancy;

public sealed class TenantSqlTests
{
    [Theory]
    [InlineData("contacts", "\"contacts\"")]
    [InlineData("tenancy_probe", "\"tenancy_probe\"")]
    public void A_plain_lowercase_identifier_is_quoted(string identifier, string expected) =>
        Assert.Equal(expected, TenantSql.Identifier(identifier));

    [Theory]
    [InlineData("")]
    [InlineData("Contacts")]                 // quoted identifiers are case-sensitive; lowercase only
    [InlineData("contacts; DROP TABLE x")]
    [InlineData("con\"tacts")]
    [InlineData("1contacts")]
    [InlineData("pg_catalog")]               // reserved system prefix
    [InlineData("public")]                   // DocRelay objects never live in the public schema
    [InlineData("information_schema")]
    [InlineData("a_very_long_identifier_that_exceeds_the_postgresql_limit_of_63_bytes")]
    public void Unsafe_identifiers_are_rejected(string identifier) =>
        Assert.Throws<ArgumentException>(() => TenantSql.Identifier(identifier));
}
