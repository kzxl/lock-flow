using LockFlow.SqlServer;
using LockFlow.UnitTests.Fakes;

namespace LockFlow.UnitTests;

public sealed class SqlIdentifierTests
{
    [Theory]
    [InlineData("dbo")]
    [InlineData("Lock_Leases")]
    [InlineData("_internal")]
    [InlineData("Table2026")]
    public void IsValid_AcceptsLettersDigitsUnderscores(string name)
    {
        Assert.True(SqlIdentifier.IsValid(name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1table")]
    [InlineData("lock leases")]
    [InlineData("leases]; DROP TABLE x;--")]
    [InlineData("dbo.leases")]
    [InlineData("tbl-name")]
    [InlineData("tbl\u00e9")]
    public void IsValid_RejectsUnsafeNames(string name)
    {
        Assert.False(SqlIdentifier.IsValid(name));
        Assert.Throws<ArgumentException>(() => SqlIdentifier.Validate(name, "name"));
    }

    [Fact]
    public void IsValid_EnforcesMaxLengthIncludingReservedPrefix()
    {
        string name125 = new string('a', 125);
        Assert.True(SqlIdentifier.IsValid(name125, 3));
        Assert.False(SqlIdentifier.IsValid(name125 + "a", 3));
        Assert.True(SqlIdentifier.IsValid(new string('a', 128)));
        Assert.False(SqlIdentifier.IsValid(new string('a', 129)));
    }

    [Fact]
    public void Quote_WrapsInBrackets()
    {
        Assert.Equal("[LockLeases]", SqlIdentifier.Quote("LockLeases"));
    }

    [Fact]
    public void IsValid_RejectsNull()
    {
        Assert.False(SqlIdentifier.IsValid(null));
    }
}

public sealed class SqlServerLockOptionsTests
{
    [Fact]
    public void Defaults_MatchDocumentedValues()
    {
        var options = new SqlServerLockOptions();
        Assert.Equal("dbo", options.SchemaName);
        Assert.Equal(string.Empty, options.TablePrefix);
        Assert.Equal("LockLeases", options.LeaseTableName);
        Assert.Equal("LockSequences", options.SequenceTableName);
        Assert.Equal(30, options.CommandTimeoutSeconds);
        Assert.Null(options.ConnectionFactory);
        Assert.Null(options.UtcNowProvider);
    }

    [Fact]
    public void Validate_RequiresConnectionStringOrFactory()
    {
        Assert.Throws<ArgumentException>(() => new SqlServerLockOptions().Validate());
        new SqlServerLockOptions { ConnectionString = "Server=.;Database=x" }.Validate();
    }

    [Fact]
    public void Validate_RejectsInvalidSchemaAndPrefix()
    {
        Assert.Throws<ArgumentException>(() => new SqlServerLockOptions { ConnectionString = "x", SchemaName = "bad schema" }.Validate());
        Assert.Throws<ArgumentException>(() => new SqlServerLockOptions { ConnectionString = "x", TablePrefix = "p-" }.Validate());
    }

    [Fact]
    public void Validate_RejectsNonPositiveCommandTimeout()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SqlServerLockOptions { ConnectionString = "x", CommandTimeoutSeconds = 0 }.Validate());
    }

    [Fact]
    public void Validate_RejectsIdenticalTableNames()
    {
        Assert.Throws<ArgumentException>(() => new SqlServerLockOptions { ConnectionString = "x", SequenceTableName = "LockLeases" }.Validate());
    }

    [Fact]
    public void Validate_RejectsPrefixedNameTooLongForPrimaryKey()
    {
        var options = new SqlServerLockOptions { ConnectionString = "x", TablePrefix = new string('p', 120), LeaseTableName = "Leases" };
        Assert.Throws<ArgumentException>(() => options.Validate());
    }

    [Fact]
    public void ConnectionFactory_TakesPrecedenceOverConnectionString()
    {
        var server = new FakeServer();
        server.Options.ConnectionString = "Server=ignored";
        Assert.IsType<FakeDbConnection>(server.Options.CreateConnection());
    }
}

public sealed class SqlServerLockStatementsTests
{
    public static IEnumerable<object[]> Configurations()
    {
        yield return new object[] { "dbo", "" };
        yield return new object[] { "locking", "App_" };
        yield return new object[] { "Ops2026", "X" };
    }

    [Theory]
    [MemberData(nameof(Configurations))]
    public void AllStatements_AreSqlServer2012Compliant(string schema, string prefix)
    {
        var statements = new SqlServerLockStatements(new SqlServerLockOptions { ConnectionString = "x", SchemaName = schema, TablePrefix = prefix });
        IReadOnlyList<KeyValuePair<string, string>> all = statements.GetAllStatements();
        Assert.Equal(9, all.Count);
        foreach (KeyValuePair<string, string> statement in all)
        {
            Assert.False(string.IsNullOrWhiteSpace(statement.Value), statement.Key);
            Assert.Empty(SqlServerLockStatements.FindForbiddenSyntax(statement.Value));
        }
    }

    [Theory]
    [InlineData("CREATE OR ALTER PROCEDURE p AS SELECT 1")]
    [InlineData("SELECT TRIM(' a ')")]
    [InlineData("SELECT STRING_AGG(x, ',') FROM t")]
    [InlineData("SELECT * FROM OPENJSON(@j)")]
    [InlineData("drop table if exists t")]
    public void FindForbiddenSyntax_DetectsPost2012Syntax(string sql)
    {
        Assert.NotEmpty(SqlServerLockStatements.FindForbiddenSyntax(sql));
    }

    [Fact]
    public void Statements_UseQualifiedQuotedNames()
    {
        var statements = new SqlServerLockStatements(new SqlServerLockOptions { ConnectionString = "x", SchemaName = "locking", TablePrefix = "App_" });
        Assert.Equal("[locking].[App_LockLeases]", statements.QualifiedLeaseTable);
        Assert.Equal("[locking].[App_LockSequences]", statements.QualifiedSequenceTable);
        Assert.Contains("[PK_App_LockLeases]", statements.EnsureLeaseTable, StringComparison.Ordinal);
        Assert.Contains("CREATE SCHEMA [locking]", statements.EnsureSchema, StringComparison.Ordinal);
        Assert.Contains("[locking].[App_LockLeases]", statements.AcquireLease, StringComparison.Ordinal);
    }

    [Fact]
    public void LeaseStatements_UseRowLockingHintsAndBigIntToken()
    {
        var statements = new SqlServerLockStatements(new SqlServerLockOptions { ConnectionString = "x" });
        Assert.Contains("WITH (UPDLOCK, HOLDLOCK)", statements.AcquireLease, StringComparison.Ordinal);
        Assert.Contains("[FencingToken] = [FencingToken] + 1", statements.AcquireLease, StringComparison.Ordinal);
        Assert.Contains("ROWLOCK", statements.RenewLease, StringComparison.Ordinal);
        Assert.Contains("ROWLOCK", statements.ReleaseLease, StringComparison.Ordinal);
        Assert.Contains("[FencingToken] BIGINT NOT NULL", statements.EnsureLeaseTable, StringComparison.Ordinal);
        Assert.DoesNotContain("DELETE", statements.ReleaseLease, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SequenceStatement_UsesUpdateThenInsertWithoutTableScans()
    {
        var statements = new SqlServerLockStatements(new SqlServerLockOptions { ConnectionString = "x" });
        string sql = statements.NextSequenceValue;
        Assert.Contains("WITH (UPDLOCK, HOLDLOCK", sql, StringComparison.Ordinal);
        Assert.Contains("IF @@ROWCOUNT = 0", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("MAX(", sql, StringComparison.OrdinalIgnoreCase);
        Assert.True(sql.IndexOf("UPDATE", StringComparison.Ordinal) < sql.IndexOf("INSERT", StringComparison.Ordinal));
    }

    [Fact]
    public void DdlStatements_AreIdempotentGuards()
    {
        var statements = new SqlServerLockStatements(new SqlServerLockOptions { ConnectionString = "x" });
        Assert.StartsWith("IF OBJECT_ID(N'[dbo].[LockLeases]', N'U') IS NULL", statements.EnsureLeaseTable, StringComparison.Ordinal);
        Assert.StartsWith("IF OBJECT_ID(N'[dbo].[LockSequences]', N'U') IS NULL", statements.EnsureSequenceTable, StringComparison.Ordinal);
        Assert.StartsWith("IF SCHEMA_ID(N'dbo') IS NULL", statements.EnsureSchema, StringComparison.Ordinal);
    }

    [Fact]
    public void AppLockStatements_CaptureReturnCode()
    {
        Assert.Contains("EXEC @ReturnCode = sys.sp_getapplock", SqlServerLockStatements.GetAppLock, StringComparison.Ordinal);
        Assert.Contains("EXEC @ReturnCode = sys.sp_releaseapplock", SqlServerLockStatements.ReleaseAppLock, StringComparison.Ordinal);
    }
}

public sealed class LockResourceNameTests
{
    [Fact]
    public void Normalize_KeepsShortNames()
    {
        Assert.Equal("orders:42", LockResourceName.Normalize("orders:42"));
    }

    [Fact]
    public void Normalize_KeepsExactly255Characters()
    {
        string name = new string('r', 255);
        Assert.Equal(name, LockResourceName.Normalize(name));
    }

    [Fact]
    public void Normalize_HashesLongNamesWithSha256()
    {
        string normalized = LockResourceName.Normalize(new string('r', 256));
        Assert.StartsWith("lockflow:sha256:", normalized, StringComparison.Ordinal);
        string hex = normalized.Substring("lockflow:sha256:".Length);
        Assert.Equal(64, hex.Length);
        Assert.Matches("^[0-9a-f]{64}$", hex);
    }

    [Fact]
    public void Normalize_IsDeterministicAndCollisionResistant()
    {
        string a = new string('a', 300);
        string b = new string('a', 299) + "b";
        Assert.Equal(LockResourceName.Normalize(a), LockResourceName.Normalize(a));
        Assert.NotEqual(LockResourceName.Normalize(a), LockResourceName.Normalize(b));
    }

    [Fact]
    public void Normalize_MatchesKnownSha256Vector()
    {
        // SHA-256("a" x 256) computed independently via System.Security.Cryptography.
        string input = new string('a', 256);
        string expected = "lockflow:sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
        Assert.Equal(expected, LockResourceName.Normalize(input));
    }

    [Fact]
    public void Normalize_RejectsEmpty()
    {
        Assert.Throws<ArgumentException>(() => LockResourceName.Normalize(" "));
    }
}
