# Dalak's changes to posthog-unity

This is PostHog's Unity SDK with the changes listed here and nothing else. Each `dalak/vX.Y.Z`
branch is PostHog's `vX.Y.Z` tag plus these changes, so the whole difference is always

```bash
git diff vX.Y.Z dalak/vX.Y.Z
```

A release of ours is a tag `vX.Y.Z-dalak.N` on that branch. The same string is the package
version and `SdkInfo.Version`, so every event says which one sent it (`$lib_version`).

## The changes

### 1. The background flush deletes its events without waiting for the player loop

**The fault.** `PostHogSDK.OnAppBackground` flushes the queue with a coroutine. A coroutine
continues only when Unity's player loop runs, and the loop stops while the app is in the
background. The request is sent and answered, but the events are deleted from disk only when the
app is next in the foreground. An app killed in the background keeps events the server already
has and sends them again on its next launch, with the same uuid. PostHog stores the second copy:
its merge of identical events needs an identical timestamp, which a resend does not have
(`sent_at` differs), and is not guaranteed even then.

**How it shows.** Rows in `events` that share a `uuid`, the copies hours apart in arrival, in
every event a game sends shortly before the player leaves it.

**The change.** That one flush runs on a thread pool thread with `HttpClient`, and deletes the
events when the answer arrives. Every other flush is PostHog's own coroutine, untouched.

| File | What |
|---|---|
| `com.posthog.unity/Runtime/Core/BackgroundFlush.cs` (new, with its `.meta`) | `EventQueue.FlushOnBackground`, `EventQueue.FlushBlocking`, `NetworkClient.SendBatchBlocking` |
| `com.posthog.unity/Runtime/Core/EventQueue.cs` | `class` → `partial class` |
| `com.posthog.unity/Runtime/Core/NetworkClient.cs` | `class` → `partial class` |
| `com.posthog.unity/Runtime/PostHogSDK.cs` | `OnAppBackground` calls `FlushOnBackground()` where it called `Flush()` |
| `tests/PostHog.Unity.Tests/BackgroundFlushTests.cs` (new) | its tests |

**What it does not cover.** A flush of the timer or of the batch threshold that is still waiting
for its answer when the app goes to the background is PostHog's coroutine, and can still be sent
twice. On WebGL, which has no threads, the background flush is the coroutine as before.

**Dropping it.** When PostHog's release no longer resends after a background kill, delete the
new files and revert the three lines.

### 2. The background flush reaches the network whatever else is in flight

**The fault.** With change 1 alone, an event captured just before the app goes to the background
could stay on the device until the next launch, or for ever if the player never came back. Three
causes, each seen on phones (8 Dec 2026): a timer or threshold flush still waiting for its answer
made the background flush skip ("already flushing"); a failed send earlier in the session set a
retry pause that the background flush respected; and `Application Backgrounded` was captured
after the flush had already taken its batch. A game that captures its own event on pause (after
PostHog's lifecycle handler) had no way to ask for a send.

**How it shows.** The last events of a session arriving at the next launch, hours or days late,
or never: about one leave in 14 on Android before this change; after it, 15 of 15 on Android and 8 of 8 on
iPhone.

**The change.**
- The background flush runs while a coroutine flush waits for its answer. The two never send the
  same event: each takes its batch out of a shared in-flight set (`TakeBatch` / `ReleaseBatch`),
  and the coroutine releases its batch when it ends.
- The background flush ignores the retry pause.
- A background flush asked for while one runs makes the running one go round again, so an event
  captured meanwhile goes too.
- `LifecycleHandler` captures `Application Backgrounded` before it starts the background flush.
- `PostHog.FlushOnBackground()` is public: a game's own pause handler calls it after capturing its
  last event.

| File | What |
|---|---|
| `com.posthog.unity/Runtime/Core/BackgroundFlush.cs` | the in-flight set, the rerun, no retry pause |
| `com.posthog.unity/Runtime/Core/EventQueue.cs` | `FlushCoroutine` takes and releases its batch through the in-flight set |
| `com.posthog.unity/Runtime/Core/LifecycleHandler.cs` | `Application Backgrounded` before the flush |
| `com.posthog.unity/Runtime/PostHogSDK.cs`, `com.posthog.unity/Runtime/PostHog.cs` | `FlushOnBackground()` |
| `tests/PostHog.Unity.Tests/BackgroundFlushTests.cs` | its tests |

**What it does not cover.** An app killed within about a second of going to the background (3 of
3 delivered at 2 s, 1 of 3 at 0.3 s on Android; the rest arrive at the next launch). On iOS a
background task around the flush would cover it.

**Dropping it.** With change 1; `FlushOnBackground` is called by the Dolap SDK, so that call goes
with it.

### 3. The version

`com.posthog.unity/package.json` and `com.posthog.unity/Runtime/Utilities/SdkInfo.Generated.cs`
carry the `-dalak.N` version.

## Moving to a new PostHog release

1. `git fetch upstream --tags`, then `git checkout -b dalak/vNEW vNEW`.
2. `git cherry-pick` the commits of the previous `dalak/` branch (`git log vOLD..dalak/vOLD`).
3. `FlushBlocking` mirrors PostHog's `EventQueue.FlushCoroutine`: read that method in the new
   release and carry over whatever changed in how a result is handled.
4. Set the version to `NEW-dalak.1`, run `bin/test`, tag `vNEW-dalak.1`.
5. Update this file if the list of touched files changed.
