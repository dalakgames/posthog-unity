using System;
using System.Threading.Tasks;
#if UNITY_IOS && !UNITY_EDITOR
using System.Runtime.InteropServices;
#endif

namespace PostHogUnity
{
    /// <summary>
    /// Runs a background flush inside an iOS background task, so the system lets the app finish
    /// the send (up to about 30 s) instead of suspending it as it leaves the foreground: without
    /// it, an app killed within a second of Home loses what the flush was sending. Other
    /// platforms keep running for a while by themselves; there it only starts the work.
    /// </summary>
    static class BackgroundTask
    {
        public static void Run(Func<Task> work)
        {
#if UNITY_IOS && !UNITY_EDITOR
            long taskId = posthog_begin_background_task();
            Task task;
            try
            {
                task = work();
            }
            catch
            {
                posthog_end_background_task(taskId);
                throw;
            }
            task.ContinueWith(_ => posthog_end_background_task(taskId));
#else
            work();
#endif
        }

#if UNITY_IOS && !UNITY_EDITOR
        [DllImport("__Internal")]
        static extern long posthog_begin_background_task();

        [DllImport("__Internal")]
        static extern void posthog_end_background_task(long taskId);
#endif
    }
}
