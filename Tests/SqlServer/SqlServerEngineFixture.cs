using System.Security.Cryptography;
using Testcontainers.MsSql;

namespace EntityFrameworkCore.Locking.SqlServer.Tests;

internal static class SqlServerEngineFixture
{
    internal static async Task<MsSqlContainer> Start(int year)
    {
        var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(SqlServerEngineFixture).Assembly.Location)));
        if (Environment.GetEnvironmentVariable("EFLSS_SYNTAX_ASSEMBLY") != digest)
            throw new InvalidOperationException(
                "The full SQL Server syntax tier must pass before starting engines. Run .\\Tests\\SqlServer\\Test.ps1.");
        var image = year switch
        {
            2017 => "2017-CU31-ubuntu-18.04@sha256:7d194c54e34cb63bca083542369485c8f4141596805611e84d8c8bab2339eede",
            2019 => "2019-CU32-ubuntu-20.04@sha256:7a879e9af3557e81a3b3ad14acd071e3638788387f394d27a9d3404b28e954ce",
            2022 => "2022-latest@sha256:4525e3efac9f3e241cb003bb2ff2a82818b502f37e12049d788b1a9fa7e13b7f",
            2025 => "2025-latest@sha256:05644dad1266ca3d445d1e8f6d2ebb9a6a03df9a39376e0f7b48917356dca9d9",
            _ => throw new ArgumentOutOfRangeException(nameof(year))
        };
        var container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:" + image)
            .WithPassword("Test!" + Guid.NewGuid().ToString("N"))
            .Build();
        try { await container.StartAsync(); }
        catch (Exception failure)
        {
            await container.DisposeAsync();
            throw new InvalidOperationException(
                $"SQL Server {year} engine acceptance could not start. Docker Linux x86-64, image access, and sufficient resources are required.", failure);
        }
        return container;
    }
}
