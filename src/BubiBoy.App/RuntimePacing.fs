namespace BubiBoy.App

open System

/// Bounded FIFO between the emulation thread and the display.
///
/// Frame production is paced by the audio buffer, which drains in device
/// period chunks (about 10 ms on WASAPI shared mode), so frames are
/// published at 10/20 ms intervals averaging the Game Boy frame period
/// rather than evenly every 16.74 ms. A latest-only mailbox turns that
/// quantization into visible frame skips on a 60 Hz display: two publishes
/// inside one vsync interval overwrite the first frame, and the following
/// interval repeats. Queueing a few frames and presenting the oldest lets
/// the display consume every produced frame; the producer is paced by
/// real-time audio at 59.73 Hz, slower than a 60 Hz display, so the queue
/// stays near empty and only absorbs bursts. When full (display stalled),
/// the oldest frame is dropped to bound latency.
type internal BoundedFrameQueue<'T>(capacity: int) =
    do
        if capacity <= 0 then
            invalidArg (nameof capacity) "Frame queue capacity must be positive."

    let gate = obj ()
    let queue = System.Collections.Generic.Queue<'T>(capacity)
    let mutable droppedFrames = 0L

    member _.Publish(value: 'T) =
        lock gate (fun () ->
            if queue.Count = capacity then
                queue.Dequeue() |> ignore
                droppedFrames <- droppedFrames + 1L

            queue.Enqueue value)

    member _.Take() =
        lock gate (fun () ->
            let value = if queue.Count > 0 then Some(queue.Dequeue()) else None
            value, queue.Count, droppedFrames)

    member _.Clear() =
        lock gate (fun () ->
            queue.Clear()
            droppedFrames <- 0L)

    member _.Snapshot() =
        lock gate (fun () -> queue.Count, droppedFrames)

module internal FramePacing =
    /// How long the emulation thread can sleep before the audio buffer is
    /// expected to drain below the target and another frame is needed.
    /// Sleeping for the computed drain time instead of polling every
    /// millisecond keeps wakeups near the frame rate; the multi-frame
    /// audio target absorbs sleep overshoot (coarse Windows timer
    /// resolution) without underrunning.
    let waitMilliseconds (bufferedFrames: int) (targetFrames: int) (sampleRate: int) =
        if sampleRate <= 0 || bufferedFrames < targetFrames then
            1
        else
            let excessFrames = bufferedFrames - targetFrames + 1
            let milliseconds = excessFrames * 1000 / sampleRate
            min 16 (max 1 milliseconds)

type internal AudioPacing(initialTargetFrames: int, fallbackTargetFrames: int, timeProvider: TimeProvider) =
    do
        if initialTargetFrames <= 0 then
            invalidArg (nameof initialTargetFrames) "Initial audio target must be positive."

        if fallbackTargetFrames < initialTargetFrames then
            invalidArg
                (nameof fallbackTargetFrames)
                "Fallback audio target must not be smaller than the initial target."

    let mutable startedAt = timeProvider.GetTimestamp()
    let mutable baselineUnderruns = 0L
    let mutable targetFrames = initialTargetFrames

    member _.Reset(underrunFrames: int64) =
        startedAt <- timeProvider.GetTimestamp()
        baselineUnderruns <- underrunFrames
        targetFrames <- initialTargetFrames

    member _.Update(underrunFrames: int64) =
        if
            targetFrames = initialTargetFrames
            && underrunFrames > baselineUnderruns
            && timeProvider.GetElapsedTime(startedAt) >= TimeSpan.FromSeconds 1.0
        then
            targetFrames <- fallbackTargetFrames

        targetFrames

type internal IAnimationFrameScheduler =
    abstract TryRequestFrame: Action<TimeSpan> -> bool

type internal FramePresentationCoordinator(scheduler: IAnimationFrameScheduler, present: unit -> unit) =
    let mutable running = false
    let mutable animationPending = false
    let mutable generation = 0L

    let rec requestAnimationFrame () =
        if running && not animationPending then
            let requestedGeneration = generation

            animationPending <-
                scheduler.TryRequestFrame(
                    Action<TimeSpan>(fun timestamp -> onAnimationFrame requestedGeneration timestamp)
                )

        animationPending

    and onAnimationFrame requestedGeneration (_: TimeSpan) =
        if requestedGeneration = generation then
            animationPending <- false

            if running then
                present ()
                requestAnimationFrame () |> ignore

    member _.Start() =
        if not running then
            generation <- generation + 1L
            running <- true
            requestAnimationFrame () |> ignore

    member _.FallbackTick() =
        if running && not animationPending then
            present ()
            requestAnimationFrame () |> ignore

    member _.NeedsFallback = running && not animationPending

    member _.Stop() =
        running <- false
        generation <- generation + 1L
        animationPending <- false
