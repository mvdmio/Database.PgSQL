using Dapper;
using JetBrains.Annotations;
using mvdmio.Database.PgSQL.Connectors;
using mvdmio.Database.PgSQL.Connectors.Bulk;
using mvdmio.Database.PgSQL.Connectors.Linq;
using mvdmio.Database.PgSQL.Dapper;
using mvdmio.Database.PgSQL.Exceptions;
using mvdmio.Database.PgSQL.Internal;
using Npgsql;
using System.Data;
using System.Diagnostics.CodeAnalysis;

namespace mvdmio.Database.PgSQL;

/// <summary>
///    Provides common methods for database access.
/// </summary>
[PublicAPI]
public class DatabaseConnection : IDisposable, IAsyncDisposable
{
   private readonly NpgsqlDataSource _datasource;
   private readonly bool _disposeDataSource;

   private readonly SemaphoreSlim _connectionLock = new(1, 1);
   private NpgsqlConnection? _openConnection;
   private volatile bool _disposed;

   internal NpgsqlConnection? Connection => _openConnection;

   /// <inheritdoc cref="DapperDatabaseConnector" />
   public DapperDatabaseConnector Dapper { get; }

   /// <inheritdoc cref="ManagementDatabaseConnector" />
   public ManagementDatabaseConnector Management { get; }

   /// <inheritdoc cref="BulkConnector" />
   public BulkConnector Bulk { get; }

   /// <inheritdoc cref="LinqDatabaseConnector" />
   public LinqDatabaseConnector Linq { get; }

   /// <inheritdoc cref="DatabaseConnectionInfo" />
   public DatabaseConnectionInfo Info { get; }

   private bool _transactionOpenedConnection;
   internal NpgsqlTransaction? Transaction { get; private set; }

   /// <summary>
   ///    Create a new database connection for a database that is reachable with the given connection string.
   ///    The connection builds and owns its data source, with the same default pool cap and name as a
   ///    <see cref="DatabaseConnectionFactory" /> built without settings gives its data sources.
   /// </summary>
   /// <param name="connectionString">The PostgreSQL connection string.</param>
   public DatabaseConnection(string connectionString) : this(connectionString, _ => { }) { }

   /// <summary>
   ///    Create a new database connection for a database that is reachable with the given connection string.
   ///    The connection builds and owns its data source, with the same default pool cap and name as a
   ///    <see cref="DatabaseConnectionFactory" /> built without settings gives its data sources.
   /// </summary>
   /// <param name="connectionString">The PostgreSQL connection string.</param>
   /// <param name="builderAction">
   ///    An optional action to configure the <see cref="NpgsqlDataSourceBuilder"/>. It runs after the defaults are applied,
   ///    so it can override them.
   /// </param>
   public DatabaseConnection(string connectionString, Action<NpgsqlDataSourceBuilder> builderAction)
      : this(BuildDataSource(connectionString, builderAction))
   {
      _disposeDataSource = true;
   }

   /// <summary>
   ///    Create a new database connection for the given datasource.
   /// </summary>
   /// <param name="dataSource">The Npgsql data source to use for database connections.</param>
   public DatabaseConnection(NpgsqlDataSource dataSource)
   {
      DefaultConfig.EnsureInitialized();

      _datasource = dataSource;

      Dapper = new DapperDatabaseConnector(this);
      Management = new ManagementDatabaseConnector(this);
      Bulk = new BulkConnector(this);
      Linq = new LinqDatabaseConnector(this);
      Info = new DatabaseConnectionInfo(dataSource.ConnectionString);
   }

   /// <summary>
   /// Releases the unmanaged resources used by this instance and optionally releases the managed resources.
   /// </summary>
   /// <returns>A task that represents the asynchronous dispose operation.</returns>
   public async ValueTask DisposeAsync()
   {
      if (_disposed)
         return;

      await _connectionLock.WaitAsync();

      try
      {
         if (_disposed)
            return;

         await Linq.DisposeAsync();

         if (_openConnection is not null)
         {
            await _openConnection.CloseAsync();
            await _openConnection.DisposeAsync();
            _openConnection = null;
         }

         if (_disposeDataSource)
            await _datasource.DisposeAsync();
      }
      finally
      {
         _disposed = true;

         _connectionLock.Release();
      }
   }

   /// <summary>
   /// Releases the unmanaged resources used by this instance and optionally releases the managed resources.
   /// </summary>
   public void Dispose()
   {
      if (_disposed)
         return;

      _connectionLock.Wait();

      try
      {
         if (_disposed)
            return;

         Linq.Dispose();

         if (_openConnection is not null)
         {
            _openConnection.Close();
            _openConnection.Dispose();
            _openConnection = null;
         }

         if (_disposeDataSource)
            _datasource.Dispose();
      }
      finally
      {
         _disposed = true;

         _connectionLock.Release();
      }
   }

   /// <summary>
   ///    Manually open the connection. This is useful when you want to keep the connection open for multiple operations.
   ///    Make sure to close the connection when you're done with it.
   /// </summary>
   /// <returns>True if the connection was opened. False if it was already open.</returns>
   /// <exception cref="ObjectDisposedException">Thrown when the connection has been disposed.</exception>
   [MemberNotNull(nameof(_openConnection))]
   public bool Open()
   {
      ObjectDisposedException.ThrowIf(_disposed, this);

      _connectionLock.Wait();

      try
      {
         if (_openConnection is not null)
            return false;

         var connection = _datasource.OpenConnection();

         try
         {
            OnConnectionOpened(connection);
         }
         catch
         {
            connection.Close();
            connection.Dispose();
            throw;
         }

         _openConnection = connection;

         return true;
      }
      finally
      {
         _connectionLock.Release();
      }
   }

   /// <summary>
   ///    Manually open the connection. This is useful when you want to keep the connection open for multiple operations.
   ///    Make sure to close the connection when you're done with it.
   /// </summary>
   /// <returns>True if the connection was opened. False if it was already open.</returns>
   /// <exception cref="ObjectDisposedException">Thrown when the connection has been disposed.</exception>
#pragma warning disable CS8774 // Member must have a non-null value when exiting
   [MemberNotNull(nameof(_openConnection))]
   public async Task<bool> OpenAsync(CancellationToken ct = default)
   {
      ObjectDisposedException.ThrowIf(_disposed, this);

      await _connectionLock.WaitAsync(ct);

      try
      {
         if (_openConnection is not null)
            return false;

         var connection = await _datasource.OpenConnectionAsync(ct);

         try
         {
            await OnConnectionOpenedAsync(connection, ct);
         }
         catch
         {
            await connection.CloseAsync();
            await connection.DisposeAsync();
            throw;
         }

         _openConnection = connection;

         return true;
      }
      finally
      {
         _connectionLock.Release();
      }
   }
#pragma warning restore CS8774

   /// <summary>
   ///    Runs each time this instance takes a connection from the pool, after the connection is open and before any statement of the caller runs on it.
   ///    Override it to run setup statements, such as <c>SELECT set_config('app.tenant_id', '42', false)</c>.
   ///    It does not run again while the instance holds the connection, for example during a transaction.
   ///    Called by <see cref="Open"/> and by <see cref="Wait(string)"/> and its overloads.
   ///    When it throws, the connection returns to the pool and the instance stays closed.
   /// </summary>
   /// <param name="connection">The open connection. Run the statements on this connection.</param>
   /// <remarks>
   ///    Do not call back into this <see cref="DatabaseConnection"/>. <see cref="Open"/> holds the connection lock while this runs, so a call back waits on itself.
   ///    <see cref="Wait(string)"/> holds no lock, but a call back takes a second connection from the pool, which on a pool of one waits for the first.
   /// </remarks>
   protected virtual void OnConnectionOpened(NpgsqlConnection connection)
   {
   }

   /// <summary>
   ///    Runs each time this instance takes a connection from the pool, after the connection is open and before any statement of the caller runs on it.
   ///    Override it to run setup statements, such as <c>SELECT set_config('app.tenant_id', '42', false)</c>.
   ///    It does not run again while the instance holds the connection, for example during a transaction.
   ///    Called by <see cref="OpenAsync"/> and by <see cref="WaitAsync(string, CancellationToken)"/> and its overloads.
   ///    When it throws, the connection returns to the pool and the instance stays closed.
   /// </summary>
   /// <param name="connection">The open connection. Run the statements on this connection.</param>
   /// <param name="ct">The cancellation token of the call that took the connection.</param>
   /// <returns>A task that completes when the setup statements have run.</returns>
   /// <remarks>
   ///    Do not call back into this <see cref="DatabaseConnection"/>. <see cref="OpenAsync"/> holds the connection lock while this runs, so a call back waits on itself.
   ///    <see cref="WaitAsync(string, CancellationToken)"/> holds no lock, but a call back takes a second connection from the pool, which on a pool of one waits for the first.
   /// </remarks>
   protected virtual Task OnConnectionOpenedAsync(NpgsqlConnection connection, CancellationToken ct)
   {
      return Task.CompletedTask;
   }

   /// <summary>
   ///    Manually close the connection. This is useful when you want to keep the connection open for multiple operations.
   /// </summary>
   /// <exception cref="ObjectDisposedException">Thrown when the connection has been disposed.</exception>
   public void Close()
   {
      ObjectDisposedException.ThrowIf(_disposed, this);

      _connectionLock.Wait();

      try
      {
         if (_openConnection is null)
            return;

         _openConnection.Close();
         _openConnection.Dispose();
         _openConnection = null;
      }
      finally
      {
         _connectionLock.Release();
      }
   }

   /// <summary>
   ///    Manually close the connection. This is useful when you want to keep the connection open for multiple operations.
   /// </summary>
   /// <exception cref="ObjectDisposedException">Thrown when the connection has been disposed.</exception>
   public async Task CloseAsync(CancellationToken ct = default)
   {
      ObjectDisposedException.ThrowIf(_disposed, this);

      await _connectionLock.WaitAsync(ct);

      try
      {
         if (_openConnection is null)
            return;

         await _openConnection.CloseAsync();
         await _openConnection.DisposeAsync();
         _openConnection = null;
      }
      finally
      {
         _connectionLock.Release();
      }
   }

   /// <summary>
   ///    Starts a new transaction on the connection if no transaction is already active.
   ///    Returns true when a transaction was started.
   /// </summary>
   /// <param name="isolationLevel">The isolation level to use for this transaction. Defaults to <see cref="IsolationLevel.ReadCommitted" /></param>
   /// <exception cref="InvalidOperationException">Thrown when a transaction has already been started on the connection.</exception>
   /// <exception cref="ObjectDisposedException">Thrown when the connection has been disposed.</exception>
   public bool BeginTransaction(IsolationLevel isolationLevel = IsolationLevel.ReadCommitted)
   {
      ObjectDisposedException.ThrowIf(_disposed, this);

      if (Transaction is not null)
         return false;

      _transactionOpenedConnection = Open();

      _connectionLock.Wait();

      try
      {
         if (Transaction is not null)
            return false;

         Transaction = _openConnection.BeginTransaction(isolationLevel);
         return true;
      }
      finally
      {
         _connectionLock.Release();
      }
   }

   /// <summary>
   ///    Starts a new transaction on the connection.
   /// </summary>
   /// <param name="isolationLevel">The isolation level to use for this transaction. Defaults to <see cref="IsolationLevel.ReadCommitted" /></param>
   /// <param name="ct">An optional token to cancel the asynchronous operation. The default value is None.</param>
   /// <exception cref="InvalidOperationException">Thrown when a transaction has already been started on the connection.</exception>
   /// <exception cref="ObjectDisposedException">Thrown when the connection has been disposed.</exception>
   public async Task<bool> BeginTransactionAsync(IsolationLevel isolationLevel = IsolationLevel.ReadCommitted, CancellationToken ct = default)
   {
      ObjectDisposedException.ThrowIf(_disposed, this);

      if (Transaction is not null)
         return false;

      _transactionOpenedConnection = await OpenAsync(ct);

      await _connectionLock.WaitAsync(ct);

      try
      {
         if (Transaction is not null)
            return false;

         Transaction = await _openConnection.BeginTransactionAsync(isolationLevel, ct);
         return true;
      }
      finally
      {
         _connectionLock.Release();
      }
   }

   /// <summary>
   ///    Commits the transaction. Must be called after <see cref="BeginTransaction" />.
   /// </summary>
   /// <exception cref="InvalidOperationException">Thrown when no transaction is active.</exception>
   /// <exception cref="ObjectDisposedException">Thrown when the connection has been disposed.</exception>
   public void CommitTransaction()
   {
      ObjectDisposedException.ThrowIf(_disposed, this);

      _connectionLock.Wait();

      try
      {
         if (Transaction is null)
            throw new InvalidOperationException("No transaction active");

         Transaction.Commit();
         Transaction.Dispose();
         Transaction = null;
      }
      finally
      {
         _connectionLock.Release();

         if (_transactionOpenedConnection)
            Close();
      }
   }

   /// <summary>
   ///    Commits the transaction. Must be called after <see cref="BeginTransaction" />.
   /// </summary>
   /// <exception cref="InvalidOperationException">Thrown when no transaction is active.</exception>
   /// <exception cref="ObjectDisposedException">Thrown when the connection has been disposed.</exception>
   public async Task CommitTransactionAsync(CancellationToken ct = default)
   {
      ObjectDisposedException.ThrowIf(_disposed, this);

      await _connectionLock.WaitAsync(ct);

      try
      {
         if (Transaction is null)
            throw new InvalidOperationException("No transaction active");

         await Transaction.CommitAsync(ct);
         await Transaction.DisposeAsync();
         Transaction = null;
      }
      finally
      {
         _connectionLock.Release();

         if (_transactionOpenedConnection)
            await CloseAsync(ct);
      }
   }

   /// <summary>
   ///    Rolls back the transaction. Must be called after <see cref="BeginTransaction" />.
   /// </summary>
   /// <exception cref="InvalidOperationException">Thrown when no transaction is active.</exception>
   /// <exception cref="ObjectDisposedException">Thrown when the connection has been disposed.</exception>
   public void RollbackTransaction()
   {
      ObjectDisposedException.ThrowIf(_disposed, this);

      _connectionLock.Wait();

      try
      {
         if (Transaction is null)
            throw new InvalidOperationException("No transaction active");

         try
         {
            Transaction.Rollback();
         }
         finally
         {
            Transaction.Dispose();
            Transaction = null;
         }
      }
      finally
      {
         _connectionLock.Release();

         if (_transactionOpenedConnection)
            Close();
      }
   }

   /// <summary>
   ///    Rolls back the transaction. Must be called after <see cref="BeginTransaction" />.
   /// </summary>
   /// <exception cref="InvalidOperationException">Thrown when no transaction is active.</exception>
   /// <exception cref="ObjectDisposedException">Thrown when the connection has been disposed.</exception>
   public async Task RollbackTransactionAsync(CancellationToken ct = default)
   {
      ObjectDisposedException.ThrowIf(_disposed, this);

      await _connectionLock.WaitAsync(ct);

      try
      {
         if (Transaction is null)
            throw new InvalidOperationException("No transaction active");

         try
         {
            await Transaction.RollbackAsync(ct);
         }
         finally
         {
            await Transaction.DisposeAsync();
            Transaction = null;
         }
      }
      finally
      {
         _connectionLock.Release();

         if (_transactionOpenedConnection)
            await CloseAsync(ct);
      }
   }

   /// <summary>
   ///   Execute the given action in a transaction. If the action fails, the transaction will be rolled back.
   /// </summary>
   public void InTransaction(Action action)
   {
      var transactionStarted = BeginTransaction();
      try
      {
         action.Invoke();

         if (transactionStarted)
            CommitTransaction();
      }
      catch
      {
         if (transactionStarted)
         {
            try
            {
               RollbackTransaction();
            }
            catch
            {
            }
         }

         throw;
      }
   }

   /// <summary>
   ///   Execute the given action in a transaction. If the action fails, the transaction will be rolled back.
   /// </summary>
   public async Task InTransactionAsync(Func<Task> action)
   {
      var transactionStarted = await BeginTransactionAsync();

      try
      {
         await action.Invoke();

         if (transactionStarted)
            await CommitTransactionAsync();
      }
      catch
      {
         if (transactionStarted)
         {
            try
            {
               await RollbackTransactionAsync();
            }
            catch
            {
            }
         }

         throw;
      }
   }

   /// <summary>
   ///   Execute the given action in a transaction. If the action fails, the transaction will be rolled back.
   /// </summary>
   public async Task<T> InTransactionAsync<T>(Func<Task<T>> action)
   {
      var transactionStarted = await BeginTransactionAsync();

      try
      {
         var result = await action.Invoke();

         if (transactionStarted)
            await CommitTransactionAsync();

         return result;
      }
      catch
      {
         if (transactionStarted)
         {
            try
            {
               await RollbackTransactionAsync();
            }
            catch
            {
            }
         }

         throw;
      }
   }

   /// <inheritdoc cref="NpgsqlConnection.Wait()"/>
   public void Wait(string channel)
   {
      var notificationConnection = _datasource.OpenConnection();

      try
      {
         OnConnectionOpened(notificationConnection);
         notificationConnection.Execute($"LISTEN {channel}");
         notificationConnection.Wait();
      }
      catch (Exception exception)
      {
         throw new QueryException($"LISTEN {channel}", exception);
      }
      finally
      {
         notificationConnection.Close();
         notificationConnection.Dispose();
      }
   }

   /// <inheritdoc cref="NpgsqlConnection.Wait(TimeSpan)"/>
   public bool Wait(string channel, TimeSpan timeout)
   {
      var notificationConnection = _datasource.OpenConnection();

      try
      {
         OnConnectionOpened(notificationConnection);
         notificationConnection.Execute($"LISTEN {channel}");
         return notificationConnection.Wait(timeout);
      }
      catch (Exception exception)
      {
         throw new QueryException($"LISTEN {channel}", exception);
      }
      finally
      {
         notificationConnection.Close();
         notificationConnection.Dispose();
      }
   }

   /// <inheritdoc cref="NpgsqlConnection.WaitAsync(CancellationToken)"/>
   public async Task WaitAsync(string channel, CancellationToken ct = default)
   {
      var notificationConnection = await _datasource.OpenConnectionAsync(ct);

      try
      {
         await OnConnectionOpenedAsync(notificationConnection, ct);
         await notificationConnection.ExecuteAsync($"LISTEN {channel}");
         await notificationConnection.WaitAsync(ct);
      }
      catch (Exception ex) when (ex is TaskCanceledException or OperationCanceledException)
      {
         throw;
      }
      catch (Exception exception)
      {
         throw new QueryException($"LISTEN {channel}", exception);
      }
      finally
      {
         await notificationConnection.CloseAsync();
         await notificationConnection.DisposeAsync();
      }
   }

   /// <inheritdoc cref="NpgsqlConnection.WaitAsync(TimeSpan, CancellationToken)"/>
   public async Task<bool> WaitAsync(string channel, TimeSpan timeout, CancellationToken ct = default)
   {
      var notificationConnection = await _datasource.OpenConnectionAsync(ct);

      try
      {
         await OnConnectionOpenedAsync(notificationConnection, ct);
         await notificationConnection.ExecuteAsync($"LISTEN {channel}");
         return await notificationConnection.WaitAsync(timeout, ct);
      }
      catch (Exception ex) when (ex is TaskCanceledException or OperationCanceledException)
      {
         throw;
      }
      catch (Exception exception)
      {
         throw new QueryException($"LISTEN {channel}", exception);
      }
      finally
      {
         await notificationConnection.CloseAsync();
         await notificationConnection.DisposeAsync();
      }
   }

   internal void OpenConnectionAndExecute(string sql, Action<NpgsqlConnection> connectionDelegate)
   {
      ArgumentNullException.ThrowIfNull(sql);

      var connectionOpened = false;

      try
      {
         connectionOpened = Open();
         connectionDelegate.Invoke(_openConnection);
      }
      catch (Exception exception)
      {
         throw new QueryException(sql, exception);
      }
      finally
      {
         if (connectionOpened)
            Close();
      }
   }

   internal async Task OpenConnectionAndExecuteAsync(string sql, Func<NpgsqlConnection, Task> connectionDelegate, CancellationToken ct = default)
   {
      ArgumentNullException.ThrowIfNull(sql);

      var connectionOpened = false;

      try
      {
         connectionOpened = await OpenAsync(ct);
         await connectionDelegate.Invoke(_openConnection);
      }
      catch (Exception exception) when (exception is not OperationCanceledException)
      {
         throw new QueryException(sql, exception);
      }
      finally
      {
         if (connectionOpened)
            await CloseAsync();
      }
   }

   internal T OpenConnectionAndExecute<T>(string sql, Func<NpgsqlConnection, T> connectionDelegate)
   {
      ArgumentNullException.ThrowIfNull(sql);

      var connectionOpened = false;

      try
      {
         connectionOpened = Open();
         return connectionDelegate.Invoke(_openConnection);
      }
      catch (Exception exception)
      {
         throw new QueryException(sql, exception);
      }
      finally
      {
         if (connectionOpened)
            Close();
      }
   }

   internal async Task<T> OpenConnectionAndExecuteAsync<T>(string sql, Func<NpgsqlConnection, Task<T>> connectionDelegate, CancellationToken ct = default)
   {
      ArgumentNullException.ThrowIfNull(sql);

      var connectionOpened = false;

      try
      {
         connectionOpened = await OpenAsync(ct);
         return await connectionDelegate.Invoke(_openConnection);
      }
      catch (Exception exception) when (exception is not OperationCanceledException)
      {
         throw new QueryException(sql, exception);
      }
      finally
      {
         if (connectionOpened)
            await CloseAsync();
      }
   }

   private static NpgsqlDataSource BuildDataSource(string connectionString, Action<NpgsqlDataSourceBuilder> builderAction)
   {
      var builder = DataSourceBuilderDefaults.Create(connectionString, new DatabaseConnectionFactorySettings());
      builderAction.Invoke(builder);
      return builder.Build();
   }
}
