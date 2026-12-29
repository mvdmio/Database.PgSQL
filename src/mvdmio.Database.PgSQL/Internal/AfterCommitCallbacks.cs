using System.Diagnostics;
using System.Runtime.ExceptionServices;

namespace mvdmio.Database.PgSQL.Internal;

internal static class AfterCommitCallbacks
{
   public static async Task RunAsync(IEnumerable<Func<Task>> callbacks)
   {
      ExceptionDispatchInfo? firstFailure = null;

      foreach (var callback in callbacks)
      {
         try
         {
            await callback.Invoke();
         }
         catch (Exception exception)
         {
            if (firstFailure is null)
               firstFailure = ExceptionDispatchInfo.Capture(exception);
            else
               Trace.TraceError($"A callback that ran after the commit failed: {exception}");
         }
      }

      firstFailure?.Throw();
   }

   public static void Run(IEnumerable<Func<Task>> callbacks)
   {
      RunAsync(callbacks.Select(BlockingUntilDone)).GetAwaiter().GetResult();
   }

   private static Func<Task> BlockingUntilDone(Func<Task> callback)
   {
      return () =>
      {
         callback.Invoke().GetAwaiter().GetResult();
         return Task.CompletedTask;
      };
   }
}
