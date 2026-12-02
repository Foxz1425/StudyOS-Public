// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StudyLife.Server.Configuration;
using StudyLife.Server.Data;
using StudyLife.Server.Services;

namespace StudyLife.Server.Tests;

/// <summary>Shared values and checks of the push relay identity tests.</summary>
internal static class PushRelayTestValues
{
    /// <summary>The built-in app id: the only one a server ever uses.</summary>
    public const string AppId = Services.Push.PushRelayApp.AppId;

    /// <summary>The relay is on by default; these settings switch it on explicitly, as an operator
    /// who wants it spelled out in the configuration would.</summary>
    public static (string Key, string? Value)[] Enabled(params (string Key, string? Value)[] more) =>
        [("PushRelay:Enabled", "true"), .. more];

    /// <summary>The contract's own key vectors (git submodule external/push-relay), read in place.</summary>
    public static (byte[] Seed, string PublicKey, string ServerId) Vector(string server)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(VectorPath(directory.FullName)))
            directory = directory.Parent;
        Assert.True(directory is not null, "contract/relay.v1/vectors/keys.json not found: is the push-relay submodule checked out?");

        using var document = JsonDocument.Parse(File.ReadAllText(VectorPath(directory!.FullName)));
        var entry = document.RootElement.GetProperty(server);
        return (Convert.FromHexString(entry.GetProperty("seed_hex").GetString()!),
            entry.GetProperty("public_b64").GetString()!,
            entry.GetProperty("server_id").GetString()!);
    }

    private static string VectorPath(string root) =>
        Path.Combine(root, "external", "push-relay", "contract", "relay.v1", "vectors", "keys.json");

    /// <summary>Every spelling a 32-byte key could leak in: base64url, base64 and hex.</summary>
    public static string[] Spellings(byte[] seed) =>
        [Base64Url.EncodeToString(seed), Convert.ToBase64String(seed), Convert.ToHexString(seed)];

    public static void AssertNoKeyIn(string text, byte[] seed)
    {
        foreach (var spelling in Spellings(seed))
            Assert.DoesNotContain(spelling, text, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// The server's push relay identity (PushRelayIdentityProvider + the SystemSecrets column): like
/// SystemSecretsServiceTests, each test builds standalone contexts against its own temp SQLite
/// file, and two contexts on one file stand for two processes (web and worker).
/// </summary>
public class PushRelayIdentityTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"studylife-relay-identity-{Guid.NewGuid():N}.db");

    private StudyLifeDb NewContext()
    {
        var options = new DbContextOptionsBuilder<StudyLifeDb>().UseSqlite($"Data Source={_dbPath}").Options;
        var db = new StudyLifeDb(options, new TestCurrentUserAccessor());
        db.Database.EnsureCreated();
        // Two connections write to one file in the race tests: wait instead of SQLITE_BUSY.
        db.Database.ExecuteSqlRaw("PRAGMA busy_timeout=5000;");
        return db;
    }

    private static SystemSecretsService Secrets(StudyLifeDb db) => new(db, TestOptions.For<VapidOptions>());

    private static PushRelayIdentityProvider Provider(
        CapturingLogger<PushRelayIdentityProvider>? logger = null, params (string Key, string? Value)[] settings) =>
        new(TestOptions.For<PushRelayOptions>(settings), logger ?? new CapturingLogger<PushRelayIdentityProvider>());

    private static Task<byte[]?> StoredKeyAsync(StudyLifeDb db) =>
        db.SystemSecrets.AsNoTracking().Select(x => x.PushRelayPrivateKey).SingleOrDefaultAsync();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try { File.Delete(f); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task IntegrationOff_GeneratesNothing_AndStoresNothing()
    {
        using var db = NewContext();
        using var provider = Provider(null, ("PushRelay:Enabled", "false"));

        await provider.InitializeAsync(Secrets(db));

        Assert.Null(provider.Identity);
        Assert.Null(provider.Current);
        Assert.False(await db.SystemSecrets.AnyAsync());
    }

    /// <summary>A pinned key does not switch a relay that the operator switched off back on.</summary>
    [Fact]
    public async Task IntegrationOff_WithAPrivateKeyConfigured_StaysOff()
    {
        using var db = NewContext();
        using var provider = Provider(null, ("PushRelay:Enabled", "false"),
            ("PushRelay:PrivateKey", Base64Url.EncodeToString(PushRelayTestValues.Vector("server_a").Seed)));

        await provider.InitializeAsync(Secrets(db));

        Assert.Null(provider.Identity);
        Assert.Null(provider.Current);
        Assert.False(await db.SystemSecrets.AnyAsync());
    }

    [Fact]
    public async Task FirstStart_GeneratesAndStoresOneKey_AndARestartLoadsTheSameIdentity()
    {
        string firstServerId;
        using (var db = NewContext())
        using (var first = Provider(null, PushRelayTestValues.Enabled()))
        {
            await first.InitializeAsync(Secrets(db));
            firstServerId = first.Current!.ServerId;
            Assert.Equal(PushRelayTestValues.AppId, first.Current.AppId);
            Assert.Equal(firstServerId, first.Identity!.ServerId);
        }

        using var dbAfterRestart = NewContext();
        using var second = Provider(null, PushRelayTestValues.Enabled());
        await second.InitializeAsync(Secrets(dbAfterRestart));

        Assert.Equal(firstServerId, second.Current!.ServerId);
        var stored = await StoredKeyAsync(dbAfterRestart);
        Assert.Equal(32, stored!.Length);
        Assert.Equal(stored, second.Identity!.ExportPrivateKey());
    }

    [Theory]
    [InlineData("server_a")]
    [InlineData("server_b")]
    public async Task ServerId_IsBase64UrlOfTheSha256OfThePublicKey_AsInTheContractVectors(string server)
    {
        var vector = PushRelayTestValues.Vector(server);
        using var db = NewContext();
        using var provider = Provider(null, PushRelayTestValues.Enabled(("PushRelay:PrivateKey", Base64Url.EncodeToString(vector.Seed))));

        await provider.InitializeAsync(Secrets(db));

        var publicKey = provider.Identity!.PublicKey.ToArray();
        Assert.Equal(vector.PublicKey, Base64Url.EncodeToString(publicKey));
        Assert.Equal(vector.ServerId, provider.Current!.ServerId);
        Assert.Equal(Base64Url.EncodeToString(SHA256.HashData(publicKey)), provider.Current.ServerId);
        Assert.Equal(43, provider.Current.ServerId.Length);
    }

    [Fact]
    public async Task ConfiguredPrivateKey_Wins_AndNothingIsWrittenToTheDatabase()
    {
        var vector = PushRelayTestValues.Vector("server_a");
        using var db = NewContext();
        // A key the database already holds must lose against the configuration, untouched.
        var stored = RandomNumberGenerator.GetBytes(32);
        db.SystemSecrets.Add(new SystemSecretsEntity { Id = 1, PushRelayPrivateKey = stored });
        await db.SaveChangesAsync();
        using var provider = Provider(null, PushRelayTestValues.Enabled(("PushRelay:PrivateKey", Base64Url.EncodeToString(vector.Seed))));

        await provider.InitializeAsync(Secrets(db));

        Assert.Equal(vector.ServerId, provider.Current!.ServerId);
        Assert.Equal(stored, await StoredKeyAsync(db));
    }

    [Fact]
    public async Task ConfiguredPrivateKey_OnAFreshDatabase_CreatesNoRowAtAll()
    {
        using var db = NewContext();
        using var provider = Provider(null, PushRelayTestValues.Enabled(
            ("PushRelay:PrivateKey", Base64Url.EncodeToString(PushRelayTestValues.Vector("server_b").Seed))));

        await provider.InitializeAsync(Secrets(db));

        Assert.NotNull(provider.Identity);
        Assert.False(await db.SystemSecrets.AnyAsync());
    }

    /// <summary>
    /// The start-up race of SystemSecretsServiceTests (web and worker start together against one
    /// empty database), for the relay identity: both processes MUST end with the same key.
    /// </summary>
    [Fact]
    public async Task TwoConcurrentProcesses_ConvergeOnTheSameIdentity()
    {
        using var dbA = NewContext();
        using var dbB = NewContext();
        using var providerA = Provider(null, PushRelayTestValues.Enabled());
        using var providerB = Provider(null, PushRelayTestValues.Enabled());

        await Task.WhenAll(
            providerA.InitializeAsync(Secrets(dbA)),
            providerB.InitializeAsync(Secrets(dbB)));

        Assert.Equal(providerA.Current!.ServerId, providerB.Current!.ServerId);
        Assert.Equal(providerA.Identity!.ExportPrivateKey(), providerB.Identity!.ExportPrivateKey());
    }

    /// <summary>The same with real parallelism: eight processes on eight threads.</summary>
    [Fact]
    public async Task ManyProcessesOnTheirOwnThreads_ConvergeOnTheSameIdentity()
    {
        var contexts = Enumerable.Range(0, 8).Select(_ => NewContext()).ToList();
        try
        {
            using var start = new ManualResetEventSlim();
            var runs = contexts.Select(db => Task.Run(async () =>
            {
                using var provider = Provider(null, PushRelayTestValues.Enabled());
                start.Wait();
                await provider.InitializeAsync(Secrets(db));
                return provider.Current!.ServerId;
            })).ToList();
            start.Set();

            var serverIds = await Task.WhenAll(runs);

            Assert.Single(serverIds.Distinct());
        }
        finally
        {
            contexts.ForEach(db => db.Dispose());
        }
    }

    /// <summary>
    /// The interleaving the atomic "set if still NULL" update exists for, made deterministic:
    /// process A has read "no key yet" and is generating its own when process B stores one. A's
    /// update must then change nothing, A must adopt B's key, and A's own key must be wiped.
    /// </summary>
    [Fact]
    public async Task LosingTheRaceAfterReadingAnEmptyRow_AdoptsTheWinnersKey_AndWipesItsOwn()
    {
        using var dbA = NewContext();
        using var dbB = NewContext();
        var serviceA = Secrets(dbA);
        var serviceB = Secrets(dbB);
        var keyOfA = RandomNumberGenerator.GetBytes(32);
        var keyOfB = RandomNumberGenerator.GetBytes(32);

        var result = await serviceA.EnsurePushRelayPrivateKeyAsync(() =>
        {
            var winner = serviceB.EnsurePushRelayPrivateKeyAsync(() => (byte[])keyOfB.Clone()).GetAwaiter().GetResult();
            Assert.True(winner.Created);
            return keyOfA;
        });

        Assert.False(result.Created);
        Assert.Equal(keyOfB, result.PrivateKey);
        Assert.Equal(keyOfB, await StoredKeyAsync(dbA));
        Assert.All(keyOfA, b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task EnsurePushRelayPrivateKey_WithAStoredKey_NeverCallsTheGenerator()
    {
        using var db = NewContext();
        var service = Secrets(db);
        var first = await service.EnsurePushRelayPrivateKeyAsync(() => RandomNumberGenerator.GetBytes(32));

        var second = await service.EnsurePushRelayPrivateKeyAsync(() => throw new InvalidOperationException("must not generate"));

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(first.PrivateKey, second.PrivateKey);
    }

    /// <summary>A damaged stored key stops the start; it is never replaced by a new identity
    /// behind the operator's back, and the error names no key byte.</summary>
    [Fact]
    public async Task StoredKeyOfTheWrongLength_StopsTheStart_WithoutReplacingOrPrintingIt()
    {
        using var db = NewContext();
        var damaged = RandomNumberGenerator.GetBytes(31);
        db.SystemSecrets.Add(new SystemSecretsEntity { Id = 1, PushRelayPrivateKey = damaged });
        await db.SaveChangesAsync();
        using var provider = Provider(null, PushRelayTestValues.Enabled());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.InitializeAsync(Secrets(db)));

        PushRelayTestValues.AssertNoKeyIn(error.ToString(), damaged);
        Assert.Null(provider.Identity);
        Assert.Null(provider.Current);
        Assert.Equal(damaged, await StoredKeyAsync(db));
    }

    [Fact]
    public async Task InitializingTwice_IsRefused()
    {
        using var db = NewContext();
        using var provider = Provider(null, PushRelayTestValues.Enabled());
        await provider.InitializeAsync(Secrets(db));

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.InitializeAsync(Secrets(db)));
    }

    [Fact]
    public async Task Dispose_WipesTheInMemoryKey()
    {
        using var db = NewContext();
        var provider = Provider(null, PushRelayTestValues.Enabled());
        await provider.InitializeAsync(Secrets(db));
        var identity = provider.Identity!;

        provider.Dispose();

        Assert.Throws<ObjectDisposedException>(() => identity.ExportPrivateKey());
    }

    /// <summary>Generating, loading and taking the key from the configuration: the provider's own
    /// log entries at every level, and every ToString() in reach, show public values only.</summary>
    [Fact]
    public async Task NoLogEntryAndNoToString_ContainsThePrivateKey()
    {
        var logger = new CapturingLogger<PushRelayIdentityProvider>();
        var configured = PushRelayTestValues.Vector("server_a").Seed;
        var withOverride = PushRelayTestValues.Enabled(("PushRelay:PrivateKey", Base64Url.EncodeToString(configured)));

        using var db = NewContext();
        using var generating = Provider(logger, PushRelayTestValues.Enabled());
        await generating.InitializeAsync(Secrets(db));
        using var loading = Provider(logger, PushRelayTestValues.Enabled());
        await loading.InitializeAsync(Secrets(db));
        using var overriding = Provider(logger, withOverride);
        await overriding.InitializeAsync(Secrets(db));
        var stored = (await StoredKeyAsync(db))!;

        Assert.Equal(3, logger.Entries.Count(e => e.Message.Contains(generating.Current!.AppId, StringComparison.Ordinal)));
        var texts = logger.Entries.Select(e => e.Everything).Concat(
        [
            generating.ToString(), generating.Current!.ToString(), generating.Identity!.ToString(),
            overriding.ToString(), overriding.Current!.ToString(), overriding.Identity!.ToString(),
            TestOptions.For<PushRelayOptions>(withOverride).Value.ToString()!,
            Provider().ToString(),
        ]);
        foreach (var text in texts)
        {
            PushRelayTestValues.AssertNoKeyIn(text, stored);
            PushRelayTestValues.AssertNoKeyIn(text, configured);
        }
        // The public half is what the entries are for.
        Assert.Contains(logger.Entries, e => e.Everything.Contains(generating.Current.ServerId, StringComparison.Ordinal));
    }
}

/// <summary>
/// The whole server with the integration switched on: every log entry of every category at every
/// level during start-up (EF Core's SQL included) is searched for the key that start generated.
/// </summary>
public class PushRelayIdentityStartupLogTests : IClassFixture<PushRelayIdentityStartupLogTests.CapturingFactory>
{
    public sealed class CapturingFactory : CustomWebApplicationFactory
    {
        public RelayRegistrationLogTests.LogCapture Capture { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            // Switches the integration on for this host (the shared test host keeps it off): the
            // identity is provisioned at start-up; nothing is sent, there is no worker here.
            builder.UseSetting("PushRelay:Enabled", "true");
            builder.ConfigureLogging(logging =>
            {
                logging.AddFilter<RelayRegistrationLogTests.LogCapture>(null, LogLevel.Trace);
                logging.AddProvider(Capture);
            });
        }
    }

    private readonly CapturingFactory _factory;

    public PushRelayIdentityStartupLogTests(CapturingFactory factory) => _factory = factory;

    [Fact]
    public async Task StartingWithTheIntegrationOn_LogsTheServerId_AndNeverTheKey()
    {
        using var client = _factory.CreateClient(); // starts the host: Program.cs provisions the identity
        var stored = await _factory.WithDbAsync(db =>
            db.SystemSecrets.AsNoTracking().Select(x => x.PushRelayPrivateKey).SingleAsync());
        var serverId = _factory.Services.GetRequiredService<IPushRelayServerInfo>().Current!.ServerId;

        var entries = _factory.Capture.Entries;

        Assert.Equal(32, stored!.Length);
        Assert.Contains(entries, e => e.Contains(serverId, StringComparison.Ordinal)); // the capture works
        Assert.Contains(entries, e => e.Contains("PushRelayPrivateKey", StringComparison.Ordinal)); // EF Core's SQL is captured too
        foreach (var entry in entries)
            PushRelayTestValues.AssertNoKeyIn(entry, stored);
    }
}

/// <summary>The migration on a real SQLite file: an installation that already has its
/// SystemSecrets row keeps it, gets the new column as NULL and its first key on the next start.</summary>
public class PushRelayIdentityMigrationTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"studylife-relayidmig-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        using (var poolProbe = new SqliteConnection($"Data Source={_dbPath}"))
            SqliteConnection.ClearPool(poolProbe);
        foreach (var f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try { File.Delete(f); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task AnExistingInstallation_KeepsItsVapidKeys_AndGetsItsRelayKeyOnTheFirstStartAfterTheMigration()
    {
        var options = new DbContextOptionsBuilder<StudyLifeDb>().UseSqlite($"Data Source={_dbPath}").Options;
        using var db = new StudyLifeDb(options, new TestCurrentUserAccessor());
        var migrator = db.GetInfrastructure().GetRequiredService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
        await migrator.MigrateAsync("AddRelayRegistrations"); // the schema before this change
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO \"SystemSecrets\" (\"Id\", \"VapidPublicKey\", \"VapidPrivateKey\", \"VapidSubject\") VALUES (1, 'pub', 'priv', 'mailto:ops@example.com')");

        await db.Database.MigrateAsync();

        var row = await db.SystemSecrets.AsNoTracking().SingleAsync();
        Assert.Equal("pub", row.VapidPublicKey);
        Assert.Equal("priv", row.VapidPrivateKey);
        Assert.Null(row.PushRelayPrivateKey);

        using var provider = new PushRelayIdentityProvider(
            TestOptions.For<PushRelayOptions>(PushRelayTestValues.Enabled()), new CapturingLogger<PushRelayIdentityProvider>());
        await provider.InitializeAsync(new SystemSecretsService(db, TestOptions.For<VapidOptions>()));

        var stored = await db.SystemSecrets.AsNoTracking().Select(x => x.PushRelayPrivateKey).SingleAsync();
        Assert.Equal(stored, provider.Identity!.ExportPrivateKey());
        Assert.Equal("priv", (await db.SystemSecrets.AsNoTracking().SingleAsync()).VapidPrivateKey);
    }
}
