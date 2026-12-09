using AwesomeAssertions;
using Dapper;
using mvdmio.Database.PgSQL.Exceptions;
using mvdmio.Database.PgSQL.Tests.Integration.Fixture;
using Npgsql;

namespace mvdmio.Database.PgSQL.Tests.Integration;

public class ConnectionHookTests
{
   private const string SET_CHECK_SQL = "SELECT set_config('app.check', 'x', false)";
   private const string READ_CHECK_SQL = "SELECT current_setting('app.check')";

   private readonly TestFixture _fixture;

   public ConnectionHookTests(TestFixture fixture)
   {
      _fixture = fixture;
   }

   private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

   public enum WaitOverload
   {
      Sync,
      SyncWithTimeout,
      Async,
      AsyncWithTimeout
   }

   [Theory]
   [InlineData(false)]
   [InlineData(true)]
   public async Task Query_WhenTheHookSetsAValue_ReadsTheValueOnTheSameCheckout(bool useAsync)
   {
      await using var dataSource = BuildSingleConnectionDataSource();
      await using var db = new HookConnection(dataSource) { HookSql = SET_CHECK_SQL };

      var value = useAsync
         ? await db.Dapper.QuerySingleAsync<string>(READ_CHECK_SQL, ct: CancellationToken)
         : db.Dapper.QuerySingle<string>(READ_CHECK_SQL);

      value.Should().Be("x");
   }

   [Fact]
   public async Task Query_OnAPlainConnectionAfterTheHookRan_DoesNotSeeTheValue()
   {
      await using var dataSource = BuildSingleConnectionDataSource();
      await using var hooked = new HookConnection(dataSource) { HookSql = SET_CHECK_SQL };
      await using var plain = new DatabaseConnection(dataSource);

      (await hooked.Dapper.QuerySingleAsync<string>(READ_CHECK_SQL, ct: CancellationToken)).Should().Be("x");

      (await plain.Dapper.QuerySingleAsync<string>(READ_CHECK_SQL, ct: CancellationToken)).Should().BeEmpty();
   }

   [Theory]
   [InlineData(false)]
   [InlineData(true)]
   public async Task Transaction_WithSeveralStatements_RunsTheHookOnce(bool useAsync)
   {
      await using var dataSource = BuildSingleConnectionDataSource();
      await using var db = new HookConnection(dataSource) { HookSql = SET_CHECK_SQL };

      if (useAsync)
      {
         await db.BeginTransactionAsync(ct: CancellationToken);
         for (var i = 0; i < 3; i++)
            await db.Dapper.QuerySingleAsync<string>(READ_CHECK_SQL, ct: CancellationToken);
         await db.CommitTransactionAsync(CancellationToken);
      }
      else
      {
         db.BeginTransaction();
         for (var i = 0; i < 3; i++)
            db.Dapper.QuerySingle<string>(READ_CHECK_SQL);
         db.CommitTransaction();
      }

      db.SyncCalls.Should().Be(useAsync ? 0 : 1);
      db.AsyncCalls.Should().Be(useAsync ? 1 : 0);
   }

   [Theory]
   [InlineData(false)]
   [InlineData(true)]
   public async Task Open_WhenTheHookThrows_ThrowsTheHooksExceptionAndReturnsTheConnectionToThePool(bool useAsync)
   {
      await using var dataSource = BuildSingleConnectionDataSource();
      var failure = new HookFailedException();
      await using var db = new HookConnection(dataSource) { HookFailure = failure };

      var thrown = useAsync
         ? await Record.ExceptionAsync(() => db.OpenAsync(CancellationToken))
         : Record.Exception(() => db.Open());

      thrown.Should().BeSameAs(failure);
      await AssertPoolHasAFreeConnectionAsync(dataSource);
   }

   [Theory]
   [InlineData(false)]
   [InlineData(true)]
   public async Task Query_WhenTheHookThrows_ThrowsQueryExceptionAndRunsTheHookAgainOnTheNextCall(bool useAsync)
   {
      await using var dataSource = BuildSingleConnectionDataSource();
      var failure = new HookFailedException();
      await using var db = new HookConnection(dataSource) { HookSql = SET_CHECK_SQL, HookFailure = failure };

      var thrown = useAsync
         ? await Record.ExceptionAsync(() => db.Dapper.QuerySingleAsync<string>(READ_CHECK_SQL, ct: CancellationToken))
         : Record.Exception(() => db.Dapper.QuerySingle<string>(READ_CHECK_SQL));

      thrown.Should().BeOfType<QueryException>().Which.InnerException.Should().BeSameAs(failure);
      await AssertPoolHasAFreeConnectionAsync(dataSource);

      db.HookFailure = null;
      var value = useAsync
         ? await db.Dapper.QuerySingleAsync<string>(READ_CHECK_SQL, ct: CancellationToken)
         : db.Dapper.QuerySingle<string>(READ_CHECK_SQL);

      value.Should().Be("x");
      db.SyncCalls.Should().Be(useAsync ? 0 : 2);
      db.AsyncCalls.Should().Be(useAsync ? 2 : 0);
   }

   [Theory]
   [InlineData(WaitOverload.Sync)]
   [InlineData(WaitOverload.SyncWithTimeout)]
   [InlineData(WaitOverload.Async)]
   [InlineData(WaitOverload.AsyncWithTimeout)]
   public async Task Wait_RunsTheMatchingHookOnceBeforeListenAndStillReceivesTheNotification(WaitOverload overload)
   {
      await using var dataSource = BuildSingleConnectionDataSource();
      await using var db = new HookConnection(dataSource) { HookSql = SET_CHECK_SQL };
      await using var notifyConnection = new NpgsqlConnection(_fixture.DbContainer.GetConnectionString());
      var channel = $"hook_{Guid.NewGuid():N}";

      using var deadline = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
      deadline.CancelAfter(TimeSpan.FromSeconds(60));
      var token = deadline.Token;

      var waitTask = StartWait(db, overload, channel, token);

      await notifyConnection.OpenAsync(token);

      while (!waitTask.IsCompleted)
      {
         await notifyConnection.ExecuteAsync(new CommandDefinition($"NOTIFY {channel}", cancellationToken: token));
         await Task.Delay(100, token);
      }

      await waitTask;

      var isSync = overload is WaitOverload.Sync or WaitOverload.SyncWithTimeout;
      db.SyncCalls.Should().Be(isSync ? 1 : 0);
      db.AsyncCalls.Should().Be(isSync ? 0 : 1);
      db.ListeningChannelCountsAtHook.Should().Equal(0);
   }

   [Theory]
   [InlineData(WaitOverload.Sync)]
   [InlineData(WaitOverload.SyncWithTimeout)]
   [InlineData(WaitOverload.Async)]
   [InlineData(WaitOverload.AsyncWithTimeout)]
   public async Task Wait_WhenTheHookThrows_ThrowsQueryExceptionAndReturnsTheConnectionToThePool(WaitOverload overload)
   {
      await using var dataSource = BuildSingleConnectionDataSource();
      var failure = new HookFailedException();
      await using var db = new HookConnection(dataSource) { HookFailure = failure };
      var channel = $"hook_{Guid.NewGuid():N}";

      var thrown = await Record.ExceptionAsync(() => StartWait(db, overload, channel, CancellationToken));

      thrown.Should().BeOfType<QueryException>().Which.InnerException.Should().BeSameAs(failure);
      await AssertPoolHasAFreeConnectionAsync(dataSource);
   }

   private NpgsqlDataSource BuildSingleConnectionDataSource()
   {
      return new NpgsqlDataSourceBuilder($"{_fixture.DbContainer.GetConnectionString()};Maximum Pool Size=1;Timeout=1").Build();
   }

   private static Task StartWait(DatabaseConnection db, WaitOverload overload, string channel, CancellationToken ct)
   {
      return overload switch
      {
         WaitOverload.Sync => Task.Run(() => db.Wait(channel), ct),
         WaitOverload.SyncWithTimeout => Task.Run(() => db.Wait(channel, TimeSpan.FromSeconds(30)), ct),
         WaitOverload.Async => db.WaitAsync(channel, ct),
         _ => db.WaitAsync(channel, TimeSpan.FromSeconds(30), ct)
      };
   }

   private static async Task AssertPoolHasAFreeConnectionAsync(NpgsqlDataSource dataSource)
   {
      await using var plain = new DatabaseConnection(dataSource);

      (await plain.Dapper.QuerySingleAsync<int>("SELECT 1", ct: CancellationToken)).Should().Be(1);
   }

   private sealed class HookFailedException : Exception;

   private sealed class HookConnection : DatabaseConnection
   {
      public HookConnection(NpgsqlDataSource dataSource)
         : base(dataSource)
      {
      }

      public string? HookSql { get; init; }
      public Exception? HookFailure { get; set; }
      public int SyncCalls { get; private set; }
      public int AsyncCalls { get; private set; }
      public List<long> ListeningChannelCountsAtHook { get; } = [];

      protected override void OnConnectionOpened(NpgsqlConnection connection)
      {
         SyncCalls++;

         if (HookFailure is not null)
            throw HookFailure;

         ListeningChannelCountsAtHook.Add(connection.ExecuteScalar<long>("SELECT count(*) FROM pg_listening_channels()"));

         if (HookSql is not null)
            connection.Execute(HookSql);
      }

      protected override async Task OnConnectionOpenedAsync(NpgsqlConnection connection, CancellationToken ct)
      {
         AsyncCalls++;

         if (HookFailure is not null)
            throw HookFailure;

         ListeningChannelCountsAtHook.Add(await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT count(*) FROM pg_listening_channels()", cancellationToken: ct)));

         if (HookSql is not null)
            await connection.ExecuteAsync(new CommandDefinition(HookSql, cancellationToken: ct));
      }
   }
}
