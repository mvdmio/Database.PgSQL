using Npgsql;

namespace mvdmio.Database.PgSQL.Internal;

internal static class AbortedTransaction
{
   private const string PROBE_SQL = "SELECT 1";

   public static bool Detect(NpgsqlTransaction transaction)
   {
      using var probe = new NpgsqlCommand(PROBE_SQL, transaction.Connection, transaction);

      try
      {
         probe.ExecuteNonQuery();
         return false;
      }
      catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InFailedSqlTransaction)
      {
         return true;
      }
   }

   public static async Task<bool> DetectAsync(NpgsqlTransaction transaction, CancellationToken ct = default)
   {
      await using var probe = new NpgsqlCommand(PROBE_SQL, transaction.Connection, transaction);

      try
      {
         await probe.ExecuteNonQueryAsync(ct);
         return false;
      }
      catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InFailedSqlTransaction)
      {
         return true;
      }
   }
}
