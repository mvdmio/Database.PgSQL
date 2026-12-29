using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using mvdmio.Database.PgSQL.Exceptions;
using mvdmio.Database.PgSQL.Tests.Integration.Fixture;
using Npgsql;
using System.Diagnostics;

namespace mvdmio.Database.PgSQL.Tests.Integration;

public class DatabaseConnectionAfterCommitTests : TestBase
{
   private static readonly TimeSpan _timeLimit = TimeSpan.FromSeconds(30);

   private readonly TestFixture _fixture;
   private readonly string _table = $"after_commit_test_{Guid.NewGuid():N}";
   private DatabaseConnection _connection = null!;
   private DatabaseConnection _reader = null!;
   private int _runs;

   public DatabaseConnectionAfterCommitTests(TestFixture fixture)
      : base(fixture)
   {
      _fixture = fixture;
   }

   public override async ValueTask InitializeAsync()
   {
      await base.InitializeAsync();

      _connection = new DatabaseConnection(_fixture.DbContainer.GetConnectionString());
      _reader = new DatabaseConnection(_fixture.DbContainer.GetConnectionString());

      await _reader.Dapper.ExecuteAsync($"CREATE TABLE {_table} (id int UNIQUE DEFERRABLE INITIALLY DEFERRED)", ct: CancellationToken);
   }

   public override async ValueTask DisposeAsync()
   {
      await _connection.DisposeAsync();
      await _reader.Dapper.ExecuteAsync($"DROP TABLE {_table}", ct: CancellationToken);
      await _reader.DisposeAsync();

      await base.DisposeAsync();
   }

   private async Task InsertAsync(DatabaseConnection connection, int id)
   {
      await connection.Dapper.ExecuteAsync($"INSERT INTO {_table} (id) VALUES ({id})", ct: CancellationToken);
   }

   private async Task<long> CountStoredRowsAsync()
   {
      return await _reader.Dapper.ExecuteScalarAsync<long>($"SELECT count(*) FROM {_table}", ct: CancellationToken);
   }

   private Task CountRun()
   {
      _runs++;
      return Task.CompletedTask;
   }

   [Fact]
   public async Task RunAfterCommitAsync_InNestedTransaction_RunsAfterTheOutermostCommit()
   {
      var events = new List<string>();

      await _connection.InTransactionAsync(async () =>
      {
         await _connection.InTransactionAsync(async () =>
         {
            await InsertAsync(_connection, 1);
            await _connection.RunAfterCommitAsync(async () => events.Add($"stored rows: {await CountStoredRowsAsync()}"));
         });

         events.Add("outer done");
      });

      events.Should().Equal("outer done", "stored rows: 1");
   }

   [Fact]
   public async Task RunAfterCommitAsync_WhenTransactionRollsBack_NeverRunsTheCallback()
   {
      await Record.ExceptionAsync(() => _connection.InTransactionAsync(async () =>
      {
         await _connection.RunAfterCommitAsync(CountRun);
         throw new InvalidOperationException("action failed");
      }));

      await _connection.InTransactionAsync(() => InsertAsync(_connection, 1));

      _runs.Should().Be(0);
   }

   [Fact]
   public async Task RunAfterCommitAsync_WithoutTransaction_HasRunTheCallbackWhenItReturns()
   {
      var storedRows = new List<long>();
      await InsertAsync(_connection, 1);

      await _connection.RunAfterCommitAsync(async () => storedRows.Add(await CountStoredRowsAsync()), CancellationToken);

      storedRows.Should().Equal(1L);
   }

   [Fact]
   public async Task RunAfterCommitAsync_WhenCallbackStartsATransactionOnTheSameConnection_Completes()
   {
      var connection = new DatabaseConnection(_fixture.DbContainer.GetConnectionString());

      await connection.InTransactionAsync(async () =>
      {
         await InsertAsync(connection, 1);
         await connection.RunAfterCommitAsync(() => connection.InTransactionAsync(() => InsertAsync(connection, 2)));
      }).WaitAsync(_timeLimit, CancellationToken);

      (await CountStoredRowsAsync()).Should().Be(2);
      await connection.DisposeAsync();
   }

   [Fact]
   public async Task RunAfterCommitAsync_WhenCallbacksThrow_RunsThemAllAndGivesTheCommitterTheFirstException()
   {
      var first = new InvalidOperationException("first callback failed");
      var second = new InvalidOperationException($"second callback failed {Guid.NewGuid():N}");
      using var traced = new StringWriter();
      using var listener = new TextWriterTraceListener(traced);
      Exception? thrown;

      Trace.Listeners.Add(listener);

      try
      {
         thrown = await Record.ExceptionAsync(() => _connection.InTransactionAsync(async () =>
         {
            await InsertAsync(_connection, 1);
            await _connection.RunAfterCommitAsync(() => throw first);
            await _connection.RunAfterCommitAsync(async () =>
            {
               await CountRun();
               throw second;
            });
         }));
      }
      finally
      {
         Trace.Listeners.Remove(listener);
      }

      thrown.Should().BeSameAs(first);
      _runs.Should().Be(1);
      traced.ToString().Should().Contain(second.Message);
      (await CountStoredRowsAsync()).Should().Be(1);
   }

   [Fact]
   public async Task InTransactionAsync_WhenCallbackThrowsWithItsOwnTransactionOpen_DoesNotRollThatBack()
   {
      var failure = new InvalidOperationException("callback failed");

      var thrown = await Record.ExceptionAsync(() => _connection.InTransactionAsync(async () =>
      {
         await _connection.RunAfterCommitAsync(async () =>
         {
            await _connection.BeginTransactionAsync(ct: CancellationToken);
            await InsertAsync(_connection, 1);
            throw failure;
         });
      }));

      await _connection.CommitTransactionAsync(CancellationToken);

      thrown.Should().BeSameAs(failure);
      (await CountStoredRowsAsync()).Should().Be(1);
   }

   [Fact]
   public async Task CommitTransaction_HasRunTheCallbackWhenItReturns_AndThrowsItsException()
   {
      var failure = new InvalidOperationException("callback failed");
      var storedRows = new List<long>();

      await _connection.BeginTransactionAsync(ct: CancellationToken);
      await InsertAsync(_connection, 1);
      await _connection.RunAfterCommitAsync(async () =>
      {
         storedRows.Add(await CountStoredRowsAsync());
         throw failure;
      }, CancellationToken);

      var thrown = Record.Exception(() => _connection.CommitTransaction());

      thrown.Should().BeSameAs(failure);
      storedRows.Should().Equal(1L);
   }

   [Fact]
   public async Task CommitTransaction_OnAThreadThatRunsNoPostedWork_RunsCallbacksThatDoNotNeedIt()
   {
      var connection = new DatabaseConnection(_fixture.DbContainer.GetConnectionString());
      await connection.BeginTransactionAsync(ct: CancellationToken);
      await connection.RunAfterCommitAsync(() => Task.Delay(50, CancellationToken), CancellationToken);
      await connection.RunAfterCommitAsync(CountRun, CancellationToken);
      var committer = new Thread(() =>
      {
         SynchronizationContext.SetSynchronizationContext(new DroppingSynchronizationContext());
         connection.CommitTransaction();
      })
      { IsBackground = true };

      committer.Start();

      committer.Join(_timeLimit).Should().BeTrue();
      _runs.Should().Be(1);
      await connection.DisposeAsync();
   }

   [Fact]
   public void InTransaction_RunsTheCallbackAfterTheCommit()
   {
      var storedRows = new List<long>();

      _connection.InTransaction(() =>
      {
         _connection.Dapper.Execute($"INSERT INTO {_table} (id) VALUES (1)");
         _ = _connection.RunAfterCommitAsync(async () => storedRows.Add(await CountStoredRowsAsync()), CancellationToken);
      });

      storedRows.Should().Equal(1L);
   }

   [Fact]
   public async Task InTransactionAsync_WithAResult_RunsTheCallbackAfterTheCommit()
   {
      var storedRows = new List<long>();

      var result = await _connection.InTransactionAsync(async () =>
      {
         await InsertAsync(_connection, 1);
         await _connection.RunAfterCommitAsync(async () => storedRows.Add(await CountStoredRowsAsync()), CancellationToken);
         return 42;
      });

      result.Should().Be(42);
      storedRows.Should().Equal(1L);
   }

   [Fact]
   public async Task InTransactionAsync_WhenTheServerRollsBackAtCommit_NeverRunsTheCallback()
   {
      Exception? swallowed = null;

      await _connection.InTransactionAsync(async () =>
      {
         await InsertAsync(_connection, 1);
         await _connection.RunAfterCommitAsync(CountRun, CancellationToken);
         swallowed = await Record.ExceptionAsync(() => _connection.Dapper.ExecuteAsync("SELECT 1/0", ct: CancellationToken));
      });

      var runsAfterTheAbortedCommit = _runs;
      await _connection.InTransactionAsync(() => InsertAsync(_connection, 2));

      swallowed.Should().BeOfType<QueryException>();
      runsAfterTheAbortedCommit.Should().Be(0);
      _runs.Should().Be(0);
      (await CountStoredRowsAsync()).Should().Be(1);
   }

   [Fact]
   public void CommitTransaction_WhenTheServerRollsBack_NeverRunsTheCallback()
   {
      _connection.BeginTransaction();
      _ = _connection.RunAfterCommitAsync(CountRun, CancellationToken);
      var swallowed = Record.Exception(() => _connection.Dapper.Execute("SELECT 1/0"));

      _connection.CommitTransaction();

      swallowed.Should().BeOfType<QueryException>();
      _runs.Should().Be(0);
   }

   [Fact]
   public async Task CommitTransactionAsync_WhenTheTokenIsCancelledAfterTheCommit_RunsTheCallbackAndDoesNotThrow()
   {
      using var cancellation = new CancellationTokenSource();
      await using var connection = new DatabaseConnection(
         _fixture.DbContainer.GetConnectionString(),
         builder => builder.UseLoggerFactory(new CancelOnCommitLogger(cancellation))
      );
      await connection.BeginTransactionAsync(ct: CancellationToken);
      await InsertAsync(connection, 1);
      await connection.RunAfterCommitAsync(CountRun, CancellationToken);

      await connection.CommitTransactionAsync(cancellation.Token);

      cancellation.IsCancellationRequested.Should().BeTrue();
      _runs.Should().Be(1);
      (await CountStoredRowsAsync()).Should().Be(1);
   }

   [Fact]
   public async Task RunAfterCommitAsync_WithACancelledToken_ThrowsAndDoesNotAddTheCallback()
   {
      await _connection.BeginTransactionAsync(ct: CancellationToken);

      var thrown = await Record.ExceptionAsync(() => _connection.RunAfterCommitAsync(CountRun, new CancellationToken(canceled: true)));
      await _connection.CommitTransactionAsync(CancellationToken);

      thrown.Should().BeAssignableTo<OperationCanceledException>();
      _runs.Should().Be(0);
   }

   [Fact]
   public async Task InTransactionAsync_WhenTheCommitFails_NeverRunsTheCallback()
   {
      var thrown = await Record.ExceptionAsync(() => _connection.InTransactionAsync(async () =>
      {
         await InsertAsync(_connection, 1);
         await InsertAsync(_connection, 1);
         await _connection.RunAfterCommitAsync(CountRun);
      }));

      await _connection.InTransactionAsync(() => InsertAsync(_connection, 2));

      thrown.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
      _runs.Should().Be(0);
   }

   [Fact]
   public async Task DisposeAsync_WithAnOpenTransaction_NeverRunsTheCallback()
   {
      await _connection.BeginTransactionAsync(ct: CancellationToken);
      await _connection.RunAfterCommitAsync(CountRun, CancellationToken);

      await _connection.DisposeAsync();

      _runs.Should().Be(0);
   }

   [Fact]
   public async Task RunAfterCommitAsync_WithNullCallbackInATransaction_ThrowsAtTheCall()
   {
      await _connection.BeginTransactionAsync(ct: CancellationToken);

      var thrown = await Record.ExceptionAsync(() => _connection.RunAfterCommitAsync(null!, CancellationToken));

      thrown.Should().BeOfType<ArgumentNullException>().Which.ParamName.Should().Be("callback");
   }

   [Fact]
   public async Task RunAfterCommitAsync_AfterDispose_ThrowsObjectDisposedException()
   {
      await _connection.DisposeAsync();

      var thrown = await Record.ExceptionAsync(() => _connection.RunAfterCommitAsync(CountRun, CancellationToken));

      thrown.Should().BeOfType<ObjectDisposedException>();
      _runs.Should().Be(0);
   }

   private sealed class DroppingSynchronizationContext : SynchronizationContext
   {
      public override void Post(SendOrPostCallback d, object? state) { }
   }

   private sealed class CancelOnCommitLogger(CancellationTokenSource cancellation) : ILoggerFactory, ILogger
   {
      public ILogger CreateLogger(string categoryName)
      {
         return this;
      }

      public void AddProvider(ILoggerProvider provider)
      {
      }

      public void Dispose()
      {
      }

      public IDisposable? BeginScope<TState>(TState state)
         where TState : notnull
      {
         return null;
      }

      public bool IsEnabled(LogLevel logLevel)
      {
         return true;
      }

      public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
      {
         if (eventId.Id == NpgsqlEventId.CommittedTransaction)
            cancellation.Cancel();
      }
   }
}
