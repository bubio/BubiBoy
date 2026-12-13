namespace BubiBoy.App.Tests

open System
open System.Collections.Concurrent
open System.Threading.Tasks
open BubiBoy.App
open Xunit

type private FakeTimeProvider() =
    inherit TimeProvider()

    let mutable timestamp = 0L

    override _.TimestampFrequency = TimeSpan.TicksPerSecond
    override _.GetTimestamp() = timestamp

    member _.Advance(value: TimeSpan) = timestamp <- timestamp + value.Ticks

type private FakeAnimationScheduler() =
    let callbacks = ConcurrentQueue<Action<TimeSpan>>()
    let mutable available = true
    let mutable requests = 0

    member _.Available
        with get () = available
        and set value = available <- value

    member _.Requests = requests

    member _.RunNext() =
        match callbacks.TryDequeue() with
        | true, callback ->
            callback.Invoke TimeSpan.Zero
            true
        | _ -> false

    interface IAnimationFrameScheduler with
        member _.TryRequestFrame(callback) =
            requests <- requests + 1

            if available then
                callbacks.Enqueue callback
                true
            else
                false

module RuntimePacingTests =
    [<Fact>]
    let ``frame queue presents oldest first and clears state`` () =
        let queue = BoundedFrameQueue<int>(4)
        Assert.Equal((0, 0L), queue.Snapshot())
        queue.Publish 1
        queue.Publish 2
        let value, pending, dropped = queue.Take()
        Assert.Equal(Some 1, value)
        Assert.Equal(1, pending)
        Assert.Equal(0L, dropped)
        let value, pending, _ = queue.Take()
        Assert.Equal(Some 2, value)
        Assert.Equal(0, pending)
        queue.Clear()
        Assert.Equal((0, 0L), queue.Snapshot())

    [<Fact>]
    let ``frame queue absorbs publish bursts without dropping`` () =
        // Audio-period quantization can publish two frames inside one vsync
        // interval; both must be presented, in order, on later ticks.
        let queue = BoundedFrameQueue<int>(4)
        queue.Publish 1
        queue.Publish 2
        queue.Publish 3
        let first, _, _ = queue.Take()
        let second, _, _ = queue.Take()
        let third, pending, dropped = queue.Take()
        Assert.Equal<int list>([ 1; 2; 3 ], [ first.Value; second.Value; third.Value ])
        Assert.Equal(0, pending)
        Assert.Equal(0L, dropped)

    [<Fact>]
    let ``frame queue drops oldest when full and stays bounded`` () =
        let queue = BoundedFrameQueue<int>(4)
        let received = ResizeArray<int>()

        for value = 1 to 100 do
            queue.Publish value
            let pending, _ = queue.Snapshot()
            Assert.InRange(pending, 0, 4)

            if value % 10 = 0 then
                let frame, _, _ = queue.Take()
                frame |> Option.iter received.Add

        // Each block of ten publishes keeps only the newest four.
        Assert.Equal<int list>([ 7; 17; 27; 37; 47; 57; 67; 77; 87; 97 ], Seq.toList received)
        // 100 published - 10 taken - 3 still queued.
        let pending, dropped = queue.Snapshot()
        Assert.Equal(3, pending)
        Assert.Equal(87L, dropped)

    [<Fact>]
    let ``frame queue supports concurrent publish and take`` () =
        let queue = BoundedFrameQueue<int>(4)

        let producer =
            Task.Run(fun () ->
                for value = 1 to 10_000 do
                    queue.Publish value)

        let consumer =
            Task.Run(fun () ->
                while not producer.IsCompleted do
                    queue.Take() |> ignore)

        Task.WaitAll(producer, consumer)
        let pending, _ = queue.Snapshot()
        Assert.InRange(pending, 0, 4)

    [<Fact>]
    let ``pacing wait sleeps until buffer drains below target`` () =
        // At the target, one audio frame (1/48000 s) of drain is enough;
        // the wait is clamped to at least 1 ms.
        Assert.Equal(1, FramePacing.waitMilliseconds 3216 3216 48000)
        // One video frame (804 audio frames) above target: about 16 ms.
        Assert.Equal(16, FramePacing.waitMilliseconds (3216 + 804) 3216 48000)
        // Far above target is capped so stop/pause stays responsive.
        Assert.Equal(16, FramePacing.waitMilliseconds 100_000 3216 48000)
        // Below target means produce now; the caller only waits at/above it,
        // but the helper still returns the minimum.
        Assert.Equal(1, FramePacing.waitMilliseconds 100 3216 48000)

    [<Fact>]
    let ``animation coordinator reschedules and ignores stale callbacks after stop`` () =
        let scheduler = FakeAnimationScheduler()
        let mutable presented = 0

        let coordinator =
            FramePresentationCoordinator(scheduler, fun () -> presented <- presented + 1)

        coordinator.Start()
        coordinator.Start()
        Assert.Equal(1, scheduler.Requests)
        Assert.True(scheduler.RunNext())
        Assert.Equal(1, presented)
        Assert.Equal(2, scheduler.Requests)
        coordinator.FallbackTick()
        Assert.Equal(1, presented)
        coordinator.Stop()
        Assert.True(scheduler.RunNext())
        Assert.Equal(1, presented)

    [<Fact>]
    let ``animation coordinator falls back and returns to animation frames`` () =
        let scheduler = FakeAnimationScheduler()
        scheduler.Available <- false
        let mutable presented = 0

        let coordinator =
            FramePresentationCoordinator(scheduler, fun () -> presented <- presented + 1)

        coordinator.Start()
        scheduler.Available <- true
        coordinator.FallbackTick()
        Assert.Equal(1, presented)
        Assert.True(scheduler.RunNext())
        Assert.Equal(2, presented)

    [<Fact>]
    let ``audio pacing promotes target after delayed underrun`` () =
        let clock = FakeTimeProvider()
        let pacing = AudioPacing(3216, 4824, clock)
        pacing.Reset 100L
        Assert.Equal(3216, pacing.Update 101L)
        clock.Advance(TimeSpan.FromSeconds 1.0)
        Assert.Equal(4824, pacing.Update 101L)
        Assert.Equal(4824, pacing.Update 100L)
