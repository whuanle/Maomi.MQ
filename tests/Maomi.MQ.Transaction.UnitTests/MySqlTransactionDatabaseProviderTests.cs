using Maomi.MQ.Transaction.Mysql;

namespace Maomi.MQ.Transaction.UnitTests;

public class MySqlTransactionDatabaseProviderTests
{
    [Theory]
    [InlineData("5.5.5-10.6.4-MariaDB-1:10.6.4+maria~focal-log", true)]
    [InlineData("5.5.5-10.5.29-MariaDB", false)]
    [InlineData("10.5.29-MariaDB", false)]
    [InlineData("10.6.0-MariaDB", true)]
    [InlineData("10.11.8-mariadb-log", true)]
    [InlineData("11.0.2-MariaDB", true)]
    [InlineData("5.5.5-10.6.4-log", false)]
    [InlineData("5.7.44-log", false)]
    [InlineData("8.0.36-0ubuntu0.22.04.1", true)]
    [InlineData("8.4.8", true)]
    [InlineData("9.0.0", true)]
    [InlineData("5.5.5-unknown-MariaDB", false)]
    [InlineData("10.x.1-MariaDB", false)]
    [InlineData("MariaDB", false)]
    [InlineData("", false)]
    public void OutboxSkipLockedDependsOnServerFamilyAndVersion(string version, bool expected)
    {
        Assert.Equal(expected, MySqlTransactionDatabaseProvider.SupportsSkipLocked(version));
    }
}
