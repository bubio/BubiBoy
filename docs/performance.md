# Performance

This document records BubiBoy's emulation-core performance work: how to measure it, what
optimizations were applied, and which approaches were measured and rejected. It exists so that
future performance changes start from data rather than intuition.

The guiding constraint is the one in `AGENTS.md`: prefer small immutable domain types, and use
tightly scoped mutation on hot paths only when it is measured or plainly necessary.

## Benchmarking

The core has a BenchmarkDotNet harness at `tests/BubiBoy.Benchmarks`. It runs against a fully
synthetic, license-safe ROM built in code (`SyntheticRom.fs`) — no commercial ROM is bundled.

```sh
# Full, stable run (reliable Mean and Allocated):
dotnet run -c Release --project tests/BubiBoy.Benchmarks -- --filter '*'

# Fast dev loop (3 iterations). Allocated is deterministic and trustworthy;
# the Mean/Error are noisy at this job length — do not compare timings across short-job runs.
dotnet run -c Release --project tests/BubiBoy.Benchmarks -- --filter '*' --job short

# A single benchmark:
dotnet run -c Release --project tests/BubiBoy.Benchmarks -- --filter '*step*'
```

Eight benchmarks are exposed, all with `[<MemoryDiagnoser>]` so allocated bytes per operation are
reported:

- `Emulator.step` — one CPU step (decode/execute with machine-cycle bus advancement -> optional
  scanline render).
- `Emulator.runFrame` — a full frame including scanline rendering and audio drain.
- focused CPU mixes for NOP, WRAM writes, CALL/RET, and CB operations on `(HL)`;
- the mixed workload with the APU powered on and off.

Always re-validate correctness alongside performance:

```sh
dotnet test BubiBoy.slnx
```

## Applied optimizations

Measured cumulative effect on an Apple M4, .NET 10, Release:

| Benchmark | Before | After | Delta |
| --- | --- | --- | --- |
| `Emulator.step` | 142.9 ns / 740 B | 111.1 ns / 441 B | -22% time / -40% alloc |
| `Emulator.runFrame` | 1.55 ms / 8.40 MB | 1.24 ms / 5.00 MB | -20% time / -40% alloc |

- **`[<Struct>]` on small leaf records.** `Timer.State`/`Registers`/`TickResult`, `Lcd.State`,
  `Cpu.Registers`, and `Cpu.State` were made struct records. The `{ x with ... }` syntax, structural
  equality, and field access are unchanged; only the heap allocation disappears (they now live inline
  in their parent / on the stack).
- **`Bus.tick` redundant allocation.** `stat` now takes the `Lcd.State` explicitly instead of building
  a throwaway `{ memory with Lcd = lcd }` copy, mirroring `statInterruptSignal`.
- **Video sprite/pixel rework** (`Video.fs`):
  - `Sprite` and `BackgroundPixel` are struct records.
  - The per-scanline `seq { } |> Seq.truncate |> Seq.sortWith |> Seq.toArray` sprite pipeline was
    replaced with an in-place fill of a fixed `Sprite[]` buffer plus an insertion sort
    (`collectLineSprites` / `compareSprites`), reproducing the previous draw-priority ordering.
  - `renderWindowPixel`'s `Option<BackgroundPixel>` return was folded into a struct-returning
    `renderBackgroundOrWindowPixel`, removing ~737 KB/frame of `Some` allocations.
- **App display path** (`src/BubiBoy.App/Program.fs`, outside the core): a single `WriteableBitmap`
  and BGRA scratch buffer are created once and written in place each frame via `writeInto` +
  `InvalidateVisual()`, instead of allocating a new bitmap and ~100 KB byte array every frame.
  `applyVolume` scales the freshly drained sample buffer in place instead of `Array.map`.
- **Video scanline scratch reuse** (`Video.fs`): the emulator step path uses a thread-local
  `RenderScratch` for sprite collection and background shade/priority arrays, avoiding three small
  array allocations on each rendered scanline without adding fields to `Emulator.Session`.
- **`[<Struct>]` on `Emulator.Session`.** `Session` is the value threaded through every step and frame.
  Making it a struct removed the per-step heap allocation for the session wrapper while keeping its
  reference fields (`Bus`, `Framebuffer`) shared. In the short dev benchmark after the scanline scratch
  reuse, this moved `Emulator.step` from ~436 B to ~372 B allocated and `Emulator.runFrame` from
  ~4.95 MB to ~4.03 MB allocated.
- **Machine-cycle CPU/bus timing.** The 2026-06-13 refactor advances Timer, LCD, and DMA at each
  four-clock CPU machine cycle. One private bus working copy is created per instruction; the
  machine-cycle loop mutates only that copy and does not allocate another `Bus.Memory`.

  Stable Apple M4 / .NET 10.0.8 results before and after the timing refactor:

  | Benchmark | Before | Machine-cycle model | Delta |
  | --- | --- | --- | --- |
  | `Emulator.step` | 111.1 ns / 441 B | 219.2 ns / 1.05 KB | +97% time / +144% alloc |
  | `Emulator.runFrame` | 1.24 ms / 5.00 MB | 2.46 ms / 11.66 MB | +98% time / +133% alloc |

  A direct version that replaced `Bus.Memory` after every machine cycle measured 226.5 ns / 1.28 KB
  per step and 2.59 ms / 14.24 MB per frame. It was not kept. The retained implementation removes
  machine-cycle-proportional bus/APU allocation, but the fixed per-instruction execution context and
  working copy remain measurable costs.
- **Deferred APU synchronization.** CPU machine cycles now accumulate hardware clocks without calling
  `Apu.tick`. The pending clocks are synchronized only before APU register access, DIV reset, speed
  switching, audio observation/drain, save-state capture, or explicit external `Bus.tick`. When NR52
  has the APU powered off, pending clocks are discarded. The pending count is private transient state,
  so save-state version 7 is unchanged.
- **Timer machine-cycle allocation removal.** Internal timer transitions now return struct tuples.
  This removed reference-tuple allocation on every CPU clock while preserving the public timer result
  types and reload-collision behavior.
- **Machine-cycle bus fast path.** Timer registers are assembled directly from the owned bus state and
  the LCD enable bit is evaluated once per machine cycle instead of repeatedly passing through the
  general memory map.
- **Single CPU completion path.** Opcode branches now write their CPU result and expected cycle count
  into the existing private execution context. Removing the private `CoreStepResult` record eliminated
  one fixed allocation per instruction while keeping public `Cpu.StepResult` as a reference record.

  Stable Apple M4 / .NET 10.0.8 results after these changes:

  | Benchmark | Machine-cycle baseline | Optimized | Delta |
  | --- | --- | --- | --- |
  | `Emulator.step` | 219.2 ns / 1.05 KiB | 138.80 ns / 421 B | -37% time / -61% alloc |
  | `Emulator.runFrame` | 2.46 ms / 11.66 MiB | 1.622 ms / 4.92 MiB | -34% time / -58% alloc |

  The optimized allocation is below the pre-machine-cycle baseline (441 B per step and 5.00 MiB per
  frame). Time remains 25% to 31% above that baseline because Timer, LCD, DMA, and interrupt-visible
  bus state are now advanced at each real machine-cycle boundary.

  Focused final results:

  | Workload | Mean | Allocated |
  | --- | ---: | ---: |
  | NOP-heavy | 98.54 ns | 366 B |
  | WRAM-write-heavy | 154.12 ns | 461 B |
  | CALL/RET-heavy | 315.64 ns | 731 B |
  | CB `(HL)`-heavy | 285.04 ns | 686 B |
  | APU enabled | 139.66 ns | 421 B |
  | APU disabled | 138.57 ns | 421 B |

## Measured and rejected

These were tried and reverted because the benchmark did not support them. Record before re-trying.

- **`[<Struct>]` on `Cpu.StepResult`: rejected.** It regressed `Emulator.step` from ~117 ns to
  ~216 ns (~+60%) despite lowering allocation, because `StepResult` is constructed and returned by
  value in every one of the ~256 opcode `match` arms, and the by-value copies cost more than the GC
  savings. It is kept as a reference record. The lesson: `[<Struct>]` is not a free win for types that
  flow by value through large/deep call sites — convert the leaf types, not the wide result wrapper.
- **`[<Struct>]` on private `CoreStepResult`: rejected.** After deferred APU synchronization and timer
  tuple cleanup, the mixed step regressed from 160.14 ns / 453 B to 275.20 ns / 405 B. Returning the
  wide struct through every opcode branch cost substantially more than the 48 B allocation saving.
  The retained single-completion-path implementation removes the record instead.
- **`inline` on tiny accessors** (`combineBytes`, `getHL`, `split16`, `preserveCarry`, …): no
  measurable effect — the JIT already inlines them. Not adopted; it only adds source noise.
- **`Video.RenderScratch` in `Emulator.Session`: rejected.** It removed the same scanline scratch
  arrays, but adding another reference field to `Session` increased every `Emulator.step` result
  allocation. The thread-local scratch keeps the public session shape stable and measured better in
  the short benchmark (`Emulator.runFrame` ~4.95 MB allocated, `Emulator.step` ~436 B allocated).
- **`[<Struct>]` on broad APU state/channel records: rejected.** Converting `Apu.State`,
  `PendingSamples`, and channel/envelope records reduced little allocation and made copies much wider.
  The short benchmark regressed to ~216 ns/426 B for `Emulator.step` and ~2.68 ms/4.83 MB for
  `Emulator.runFrame`, so the APU records remain reference records for now.

## Notes for future work

- **`Bus.Memory` is deliberately a reference record**, not a struct. With 27 fields (including several
  arrays) a struct would be copied by value on every `{ with }` and every pass-through. Its internal
  byte arrays (`Vram`/`Wram`/`Oam`/`Io`/`Hram`) are mutated in place. Timer, LCD, APU, and HDMA scalar
  fields are mutable only so a private per-instruction working copy can advance without allocating a
  replacement record on every machine cycle; public bus transitions still return the resulting
  `Memory` value.
- **.NET 10 JIT escape analysis** already stack-allocates short-lived, non-escaping records. Removing
  the `{ memory with Lcd = lcd }` temporary did not change measured allocation for that reason. Only
  objects that *escape* — returned from a step and threaded through `Session` — cost heap. Focus
  allocation work on escaping values.
- **Deferred high-risk lever** if more throughput is needed: replace the per-instruction
  `Bus.Memory` working copy and `Cpu.Execution` reference record with a measured ownership-safe
  struct/byref design. Current allocation is already below the pre-machine-cycle baseline, so this
  broad signature rewrite was not justified in this pass. Mutating the caller's bus value would break
  state-transition expectations and is not an acceptable shortcut.

## Whole-copy removal on write paths (2026-12-13)

Cartridge RAM, CGB palette RAM, and the APU register Io array were copied on
every written byte, unlike the other bus byte arrays which are already mutated
in place. They now mutate in place too; snapshots still copy on capture. APU
register writes also rebuild only the written channel instead of all four
(rebuilding the others from unchanged registers is idempotent), bank
normalization uses a mask for power-of-two bank counts, and the boot-ROM read
check no longer allocates an `Option.bind` closure per bus read.

Measured with a focused harness (Release, .NET 10, synthetic MBC5/CGB/APU
sessions; allocation is the deterministic signal):

| Path | Before | After |
| --- | --- | --- |
| SRAM byte write, 128 KiB RAM | 19,609 ns / 131,587 B | ~330 ns / 168 B |
| APU register write (NR12) | 570 ns / 784 B | ~340-470 ns / 360 B |
| CGB palette write | 146 ns / 256 B | ~47 ns / 0 B |
| Banked ROM read | 53 ns / 0 B | ~29-63 ns / 0 B |

The BenchmarkDotNet synthetic ROM is ROM-only and does not exercise these
paths, so `Emulator.runFrame` allocation is unchanged (5,159,555 B, short job).

Measured and rejected in the same pass: `[<Struct>]` on the MBC state records
and `MbcState` union. MBC5 bank-switch writes went from 288 B to 296 B
allocated with no time win, because the wider struct is copied inside every
`CartridgeImage`/`Bus.Memory` replacement.

## Instruction-loop and machine-cycle allocation removal (2026-12-13)

The dominant cost was not the instruction dispatch but per-machine-cycle
device advancement. `Timer.tickCore` compared `ReloadDelay = Some 1` inside
its per-cycle loop, constructing an option value on every cycle: 96 B
allocated per machine cycle, about 1.7 MB per frame. It now collapses the
span (at most 4 cycles from the bus; the selected divider bit's period is at
least 16) into direct arithmetic: the falling-edge offset, reload
completion, and overflow are computed without iterating, preserving the
exact cycle TIMA increments, reloads from TMA, and the timer interrupt is
requested. Longer spans keep the per-cycle loop with the comparison written
as a pattern match. Equivalence with the previous implementation was
checked against a reference implementation over 200,000 randomized states
(cycles 0-8, random divider/TIMA/TMA/TAC/reload delay), plus the Mooneye
timer acceptance ROMs.

Also in this pass:

- `Lcd.tick` avoids integer division when the span crosses at most one
  scanline boundary (the bus advances one machine cycle at a time).
- The per-instruction `Cpu.Execution` context is reused per thread
  (mirroring Video's thread-local render scratch) instead of allocated per
  step. `Cpu.step` never re-enters itself and every field is reset per step.
- `pendingInterrupt` reads IE/IF directly instead of through the full bus
  dispatch and returns a struct tuple instead of an option/tuple.
  `Emulator.step` reads LCDC directly instead of through `Bus.readByte`.
- CPU helper tuples (`split16`, `inc8`/`dec8`, CB rotate/shift/swap,
  stack push/pop, indexed-register write) and APU `tickWave`/`tickNoise`
  return struct tuples instead of allocating reference tuples.
- STAT status and interrupt signal are computed in one pass per machine
  cycle; TMA/TAC are no longer written back unchanged.

Measured on the CI-class VM (short job; allocation is the deterministic
signal, timings are noisy and not comparable to the Apple M4 numbers above):

| Benchmark | Before | After |
| --- | ---: | ---: |
| `Emulator.step` | 421 B | 216 B |
| `Emulator.runFrame` | 5,159,555 B | 2,778,171 B |
| `Timer.tick` 4 cycles | ~236 ns / 96 B | ~93 ns / 0 B |

Focused workloads (NOP, WRAM-write, CALL/RET, CB `(HL)`) all measure
216 B/step after this pass; the remainder is the per-instruction
`Bus.Memory` working copy plus the public `Cpu.StepResult` record.
Removing the working copy would mutate the caller's bus value, which the
notes above reject; shrinking it (splitting cold fields out of
`Bus.Memory`) or deferred Timer/LCD synchronization are the next levers.

## Bus working-copy shrink, APU chunk locals, tile-unit PPU (2026-12-13)

The remaining per-step allocation was the `Bus.Memory` working copy plus the
public `Cpu.StepResult` record (216 B/step), and per-frame the APU copied its
whole state (plus channel records) on every sample chunk (~800/frame).

- `Cpu.stepValues` (internal) returns cpu/bus/cycles as a struct tuple; the
  emulator frame loop uses it and no longer allocates `StepResult` per
  instruction. Public `Cpu.step` is unchanged and wraps it. This does not
  contradict the rejected `[<Struct>] StepResult` experiment: the record is
  now constructed once in the wrapper, not in every opcode arm.
- `Bus.Memory` cold fields (cartridge, mode, boot ROM, VRAM/WRAM/OAM/IO/HRAM
  arrays, banks, palette RAM, speed flags, joypad) moved into a shared
  private `ColdState` record. The per-instruction working copy now carries
  only the hot fields (HDMA, Timer, LCD, APU, pending APU cycles, IE) plus
  the cold reference. The tradeoff: replacing a cold field (MBC bank switch,
  SRAM write, joypad, bank registers) now copies both records — MBC5 bank
  switch writes measured 288 B -> 320 B, SRAM writes 168 B -> 200 B — in
  exchange for shrinking every instruction's copy. Bank switches are orders
  of magnitude rarer than instructions, so this is a clear net win.
- `Apu.tick` keeps scalar state in locals across its sample-chunk loop and
  materializes a `State` record only at frame-sequencer events and on
  return. `mixSample` takes resolved channel outputs instead of option
  overrides, and wave output units take an explicit position instead of a
  copied channel record. PCM output is bit-identical (hash-checked over a
  channels-on synthetic session).
- PPU background/window rendering is tile-unit: tile index, attributes, and
  bitplane bytes are fetched once per tile segment, and all BG/OBJ palette
  colors are resolved once per scanline into scratch tables. Sprite rows
  likewise fetch bitplane bytes once. Framebuffer output is bit-identical
  (hash-checked over synthetic DMG and CGB scenes with window, scroll,
  flips, and 40 sprites).

Measured on the CI-class VM (short job / focused harness; allocation is the
deterministic signal):

| Benchmark | Before | After |
| --- | ---: | ---: |
| `Emulator.step` | 216 B | 80 B |
| `Emulator.runFrame` | 2,778,171 B | 944,549 B |
| APU overhead per frame (default session) | ~324 KB | ~35 KB |
| `Video.renderFrame` DMG scene | ~0.60 ms | ~0.30 ms |
| `Video.renderFrame` CGB scene | ~0.87 ms | ~0.37 ms |

The remaining per-step allocation is essentially the shrunken `Bus.Memory`
working copy. Removing it would mutate the caller's bus value, which the
notes above reject; deferred Timer/LCD synchronization is the next lever if
more throughput is needed.

## Frame queue and pacing (2026-12-13)

After the allocation slices, real games still skipped frames frequently on
a 60 Hz laptop panel while audio never underran. The cause was presentation
timing, not emulation throughput:

- Frame production is paced by the audio buffer (target: 4 video frames of
  audio). The device drains that buffer in period chunks (about 10 ms on
  WASAPI shared mode), so the emulation thread publishes frames at 10/20 ms
  intervals averaging the 16.74 ms Game Boy period, not evenly.
- The display took frames from a latest-only mailbox at vsync. Two publishes
  inside one vsync interval overwrote the first frame (visible skip), and
  the next interval repeated. A discrete-time simulation of this loop
  (10 ms audio period, 60 Hz vsync) produced roughly 460-720 overwritten
  frames per minute depending on sleep granularity, matching the symptom;
  a high-refresh display or a smaller audio period hides it, which is why
  it was machine-dependent.
- The display path itself was already cheap with the filter off: reused
  `WriteableBitmap`, one 160x144 conversion. The conversion is now a
  `Buffer.BlockCopy` (packed ARGB is Bgra8888 in little-endian memory),
  measured 69.7 us -> 2.8 us per frame on the VM harness. The LCD filter,
  when on, generated both grid and subpixel variants every frame with
  `Math.Pow` per channel (~9.8 ms/frame on the VM); it now builds only the
  variant the current display scale draws, with byte LUTs instead of Pow
  (grid ~2.4 ms, subpixel ~5.3 ms on the same harness, before hoisting the
  scale LUTs out of the pixel loops).

Changes:

- `LatestFrameMailbox` replaced by `BoundedFrameQueue` (capacity 4,
  matching the audio target depth). The display presents the oldest queued
  frame; the producer is paced by real-time audio at 59.73 Hz, slower than
  a 60 Hz display, so the queue stays near empty and only absorbs publish
  bursts. When full (display stalled) the oldest frame is dropped to bound
  latency. The same simulation with the queue drops ~1 frame/minute and
  repeats ~15/minute (the 59.73 vs 60 Hz beat), instead of hundreds of
  skips. Added latency is under one frame in steady state.
- The emulation thread no longer polls `Thread.Sleep 1` while waiting for
  the audio buffer to drain; it sleeps for the computed drain time
  (`FramePacing.waitMilliseconds`, capped at 16 ms). The 4-frame audio
  target absorbs sleep overshoot from coarse Windows timer resolution.
  Idle waits (no session / audio stopped) sleep 10 ms instead of 1 ms.

Real-device verification (60 Hz panel, filter off and on) is still needed;
the VM cannot measure Avalonia presentation or WASAPI period behavior.
