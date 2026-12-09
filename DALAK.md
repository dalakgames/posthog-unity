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
3 delivered at 2 s, 1 of 3 at 0.3 s on Android; the rest arrive at the next launch). On iOS the
background task of change 3 covers it.

**Dropping it.** With change 1; `FlushOnBackground` is called by the Dolap SDK, so that call goes
with it.

### 3. Session replay follows the project's setting and keeps a session's end

**The fault.** PostHog's Unity replay recorded whenever the app turned it on: it asked `/flags`
without `config=true`, so it never learned the project's "Record user sessions", sample rate or
minimum duration, and it started at the end of `Setup`, before any answer. Its frames waited in
memory for a coroutine flush, which stops with the player loop when the app goes to the
background, so the last seconds of a session, the ones that show why a player left, were lost
when the app was not resumed. Each screenshot was a new `Texture2D`, flipped through
`GetPixels()` and JPEG-encoded on the main thread.

**How it shows.** A recording that ends 10 s or more before the player left, or no recording of a
session killed soon after Home; recordings of a project whose replay is off; a frame hitch every
second (the worst frame 107 ms against 62 ms without replay on a Samsung A13, 8 Dec 2026).

**The change.**
- `/flags` is asked with `config=true`; `ReplaySettings` reads `sessionRecording` (`false`, or the
  sample rate as a string or a number, the minimum duration, the linked flag) and keeps it in
  storage. Replay starts only once a setting is known, the cached one at launch or a fresh one,
  and is decided again for each new session and each fresh answer. The sample is decided from the
  session id (FNV-1a), so a session keeps its answer across restarts.
- `ReplayQueue` holds a session's frames until it has recorded the minimum duration: a shorter
  session is never sent.
- On background, the replay queue is sent from a worker thread (`FlushOnBackground`, mirroring its
  `FlushCoroutine`), sharing an in-flight set with the coroutine so no frame is sent twice. On iOS
  both background flushes run inside a background task (`BackgroundTask.cs`,
  `Plugins/iOS/PostHogBackgroundTask.mm`).
- The screenshot is scaled and flipped in one `Graphics.Blit`; the readback's bytes are
  JPEG-encoded (`ImageConversion.EncodeArrayToJPG`) and base64-encoded on a worker thread, and the
  result is enqueued on the main thread in `Update`.
- `PostHogSDK.IsSessionReplayRecording` is true while a session is recorded, also in the
  background (`IsSessionReplayActive` reads false once replay pauses, which is before a game's own
  pause handler runs).

| File | What |
|---|---|
| `com.posthog.unity/Runtime/SessionReplay/ReplaySettings.cs` | the setting, sampling, linked flag, cache |
| `com.posthog.unity/Runtime/SessionReplay/ReplayQueue.cs` | the hold, the in-flight set, the background flush |
| `com.posthog.unity/Runtime/SessionReplay/SessionReplayIntegration.cs` | `ApplySettings`, the per-session decision, the encoded-screenshot queue |
| `com.posthog.unity/Runtime/SessionReplay/ScreenshotCapture.cs` | the GPU flip, encoding off the main thread |
| `com.posthog.unity/Runtime/Core/NetworkClient.cs`, `com.posthog.unity/Runtime/FeatureFlags/FeatureFlagManager.cs` | `config=true`, `OnReplaySettingsLoaded` |
| `com.posthog.unity/Runtime/Core/BackgroundTask.cs`, `com.posthog.unity/Runtime/Plugins/iOS/PostHogBackgroundTask.mm`, `com.posthog.unity/Runtime/Core/BackgroundFlush.cs` | the iOS background task |
| `com.posthog.unity/Runtime/PostHogSDK.cs` | replay waits for the setting; `IsSessionReplayRecording` |
| `tests/PostHog.Unity.Tests/SessionReplaySettingsTests.cs` | its tests |

**Measured (8 Dec 2026, the Dolap test app at 0.45 scale, quality 50, a send every 6 events).**
Android, killed 0.3, 1 and 2 s after Home: every leave's recording ends 1.2 to 2.0 s before it
(one capture interval). iPhone, killed from the app switcher 3 to 30 s after: within 1 s. Turning
replay off in the project stops it at the next cold start, without a build.

**What it does not cover.** Frames still on the device when the app is killed are lost: an app
sends every `FlushAt` events, so a lower `FlushAt` loses less. Triggers set in a project
(`session_recording_trigger_groups`) are not read.

**Dropping it.** The Dolap SDK reads `IsSessionReplayRecording`; that call goes with it.

### 4. Session replay reads taps from the Input System

**The fault.** `SessionReplayIntegration.TrackInput` read taps with `UnityEngine.Input` every frame
while recording. In a game whose Active Input Handling is the Input System only, every such call
throws `InvalidOperationException`, which PostHog's exception capture sends as `$exception`.

**How it shows.** About one `$exception` a second for the whole of a recorded session ("You are
trying to read Input using the UnityEngine.Input class…", 197 in a 198 s session of the game
template, 9 Dec 2026), and recordings with no taps (`click_count` and `active_seconds` 0).

**The change.** With the Input System package installed and active (`POSTHOG_INPUT_SYSTEM`, a
version define on `com.unity.inputsystem`, and Unity's `ENABLE_INPUT_SYSTEM`), taps come from
Enhanced Touch's `Touch.activeTouches`; replay's `Start` enables Enhanced Touch and `Stop` disables
it (both are counted, so a game's own use of it is kept). A game on the old input only keeps
PostHog's code. The assembly references `Unity.InputSystem` by name, which a game without the
package ignores. Measured on the same template after it (9 Dec 2026): 14 taps recorded, no
`InvalidOperationException`; the Dolap test app (old input) compiles on the old path.

| File | What |
|---|---|
| `com.posthog.unity/Runtime/PostHog.asmdef` | the `Unity.InputSystem` reference and the version define |
| `com.posthog.unity/Runtime/SessionReplay/SessionReplayIntegration.cs` | `TrackInput`, Enhanced Touch in `Start` and `Stop` |

**What it does not cover.** Mouse clicks in the editor on the Input System (touches only, Enhanced
Touch's), and a game that sets Both reads the Input System.

**Dropping it.** When PostHog's release reads the Input System itself, revert the two files.

### 5. Opened and Backgrounded are sent once per change

**The fault.** `LifecycleHandler` called `HandleForeground`/`HandleBackground` from both
`OnApplicationFocus` and `OnApplicationPause`, and neither checked the app's state. Android raises
both for one change (Home: focus lost, then paused; back: resumed, then focused), and at launch the
first focus followed the Opened that `Setup` sends.

**How it shows.** Every `Application Opened` and `Application Backgrounded` twice, 0.1 to 0.2 s
apart (the game template's project, 9 Dec 2026: every background of the week doubled), and the
background callbacks (session, replay pause, background flush) run twice. Unchanged upstream up to
2 Dec 2026.

**The change.** `_inForeground`, set after `Setup`'s Opened: `HandleForeground` runs only when it
is false and `HandleBackground` only when it is true. A focus loss alone (the notification shade)
still sends one Backgrounded and one Opened. Measured on the Dolap test app on Android (9 Dec 2026):
three Home-and-back cycles sent one Installed, then Opened and Backgrounded once each, every
background's batch sent.

| File | What |
|---|---|
| `com.posthog.unity/Runtime/Core/LifecycleHandler.cs` | `_inForeground` and the two checks |

**Dropping it.** When PostHog's release sends each once, revert the file.

### 6. The version

`com.posthog.unity/package.json` and `com.posthog.unity/Runtime/Utilities/SdkInfo.Generated.cs`
carry the `-dalak.N` version.

## Moving to a new PostHog release

1. `git fetch upstream --tags`, then `git checkout -b dalak/vNEW vNEW`.
2. `git cherry-pick` the commits of the previous `dalak/` branch (`git log vOLD..dalak/vOLD`).
3. `FlushBlocking` mirrors PostHog's `EventQueue.FlushCoroutine`, and `ReplayQueue.FlushBlocking`
   its `ReplayQueue.FlushCoroutine`: read those methods in the new release and carry over whatever
   changed in how a result is handled.
4. Set the version to `NEW-dalak.1`, run `bin/test`, tag `vNEW-dalak.1`.
5. Update this file if the list of touched files changed.
