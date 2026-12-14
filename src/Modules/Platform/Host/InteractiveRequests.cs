using System;
using System.Collections.Generic;
using System.Threading;

namespace ReignServer
{
    internal static class InteractiveRequests
    {
        internal static int InteractiveRequestCount;
        internal static long LastInteractiveRequestCompletedUtcTicks;

        internal static Dictionary<string, object> RunInteractiveRequest(Func<Dictionary<string, object>> request)
        {
            int active = Interlocked.Increment(ref InteractiveRequestCount);
            try
            {
                using var trace = OperationsService.BeginReignSpan("interaction.production", new Dictionary<string, object>
                { ["activeRequests"] = active });
                try { return request(); }
                catch (Exception ex)
                {
                    trace.Fail(ex);
                    throw;
                }
            }
            finally
            {
                // Always release background work even if tracing failed to start or finish.
                Interlocked.Exchange(ref LastInteractiveRequestCompletedUtcTicks, DateTime.UtcNow.Ticks);
                Interlocked.Decrement(ref InteractiveRequestCount);
            }
        }

        internal static bool InteractiveRequestActiveOrRecent(int quietPeriodMilliseconds = 2000)
        {
            if (Volatile.Read(ref InteractiveRequestCount) > 0)
            {
                return true;
            }

            long completedTicks = Interlocked.Read(ref LastInteractiveRequestCompletedUtcTicks);
            if (completedTicks <= 0)
            {
                return false;
            }

            long elapsedTicks = DateTime.UtcNow.Ticks - completedTicks;
            return elapsedTicks >= 0 && elapsedTicks < TimeSpan.FromMilliseconds(Math.Max(0, quietPeriodMilliseconds)).Ticks;
        }

        internal static void WaitForInteractiveRequests()
        {
            bool announced = false;
            while (Volatile.Read(ref InteractiveRequestCount) > 0)
            {
                if (!announced)
                {
                    announced = true;
                    OperationsService.LogOperational("characters.construct_batch_paused", new Dictionary<string, object>
                    {
                        ["reason"] = "interactive_request_active",
                        ["activeInteractiveRequests"] = Volatile.Read(ref InteractiveRequestCount)
                    });
                }

                Thread.Sleep(250);
            }
        }
    }
}
