#import <UIKit/UIKit.h>

// The iOS half of BackgroundTask.cs: a background task around PostHog's background flushes.
// Both calls are safe from any thread.
extern "C" {

long posthog_begin_background_task()
{
    __block UIBackgroundTaskIdentifier taskId = UIBackgroundTaskInvalid;
    taskId = [[UIApplication sharedApplication] beginBackgroundTaskWithName:@"PostHogFlush" expirationHandler:^{
        // Out of time: end it, or iOS kills the app.
        [[UIApplication sharedApplication] endBackgroundTask:taskId];
        taskId = UIBackgroundTaskInvalid;
    }];
    return (long)taskId;
}

void posthog_end_background_task(long taskId)
{
    if ((UIBackgroundTaskIdentifier)taskId != UIBackgroundTaskInvalid)
    {
        [[UIApplication sharedApplication] endBackgroundTask:(UIBackgroundTaskIdentifier)taskId];
    }
}

}
