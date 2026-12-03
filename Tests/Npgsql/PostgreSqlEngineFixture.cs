using Testcontainers.PostgreSql;
using Xunit;

namespace EntityFrameworkCore.Locking.Npgsql.Tests.Npgsql;

/// <summary>
/// Defines the xUnit collection that serializes access to the PostgreSQL engine fixture.
/// </summary>
/// <remarks>
/// The fixture starts one container for each currently supported PostgreSQL major version. It is
/// used only by the server-acceptance tier; the SQL syntax-generation tests remain independent of
/// Docker so they can be run first and fail before any engine assessment begins.
/// </remarks>
[CollectionDefinition(Name)]
public sealed class PostgreSqlEngineCollection : ICollectionFixture<PostgreSqlEngineFixture>
{
    /// <summary>
    /// Gets the stable xUnit collection name shared by the definition and engine test class.
    /// </summary>
    public const string Name = "PostgreSQL engine";
}

/// <summary>
/// Provisions and owns the PostgreSQL containers used for black-box server acceptance tests.
/// </summary>
/// <remarks>
/// One official <c>postgres</c> container is prepared for each supported major version:
/// 15, 16, 17, 18, and 19. A container is not shared with the syntax-generation tier and is
/// exposed to tests only through its mapped connection string. It receives the final SQL produced
/// by the combined EF Core, Npgsql provider, and row-lock interceptor black box. No internal
/// translation stage is assessed. Docker must be reachable and the image pull/start/readiness
/// operations must succeed; otherwise fixture initialization fails with an actionable exception
/// rather than silently skipping engine coverage.
/// </remarks>
public sealed class PostgreSqlEngineFixture : IAsyncLifetime
{
    private readonly Dictionary<string, PostgreSqlContainer> containers = [];

    /// <summary>
    /// Gets the PostgreSQL major versions covered by the engine acceptance matrix.
    /// </summary>
    public static IReadOnlyList<string> SupportedVersions => ["15", "16", "17", "18", "19"];

    /// <summary>
    /// Gets the mapped Testcontainers connection string for a prepared major version.
    /// </summary>
    /// <param name="version">A value included in <see cref="SupportedVersions"/>.</param>
    /// <returns>A connection string for the ready container serving that major version.</returns>
    /// <exception cref="KeyNotFoundException">
    /// The requested version is not one of the versions prepared by this fixture.
    /// </exception>
    public string ConnectionString(string version) => containers[version].GetConnectionString();

    /// <summary>
    /// Starts and waits for all supported PostgreSQL engine containers.
    /// </summary>
    /// <returns>A task that completes after every configured container reports ready.</returns>
    /// <remarks>
    /// Each image is addressed explicitly as <c>postgres:{major}</c>. Testcontainers selects the
    /// host port, waits for PostgreSQL readiness, and stores the resulting connection endpoint.
    /// Startup proceeds in version order; if any image cannot be pulled or any container cannot
    /// start, all containers started so far are disposed and initialization throws
    /// <see cref="InvalidOperationException"/>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// Docker is unavailable, or a configured image cannot be pulled or started successfully.
    /// </exception>
    public async Task InitializeAsync()
    {
        try
        {
            foreach (var version in SupportedVersions)
            {
                var container = new PostgreSqlBuilder($"postgres:{version}").Build();

                containers.Add(version, container);
                await container.StartAsync();
            }
        }
        catch (Exception exception)
        {
            await DisposeAsync();
            throw new InvalidOperationException(
                "PostgreSQL engine tests could not start. Docker must be available and able to pull the configured postgres images. " +
                "The syntax-only row-lock tests can still be run independently.",
                exception);
        }
    }

    /// <summary>
    /// Stops and removes all containers owned by this fixture, in reverse startup order.
    /// </summary>
    /// <returns>A task that completes after container resources have been disposed.</returns>
    /// <remarks>
    /// Cleanup runs both after successful engine tests and during failed initialization. The
    /// backing dictionary is cleared only after each container's asynchronous disposal completes.
    /// </remarks>
    public async Task DisposeAsync()
    {
        foreach (var container in containers.Values.Reverse())
        {
            await container.DisposeAsync();
        }

        containers.Clear();
    }
}
