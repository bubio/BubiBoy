namespace BubiBoy.Core

/// Models the four audio channels, frame sequencer, and stereo sample generation.
module Apu =
    /// The output sample rate in hertz.
    [<Literal>]
    let SampleRate = 48_000

    [<Literal>]
    let private FrameSequencerPeriodCycles = 8192

    [<Literal>]
    let private MaxVolume = 15

    /// Contains one normalized stereo audio sample.
    [<Struct>]
    type Sample = { Left: single; Right: single }

    /// Owns the buffered samples that have not yet been drained.
    type PendingSamples =
        private { Buffer: Sample[]; Count: int }

    /// Identifies whether an envelope raises or lowers channel volume.
    type EnvelopeDirection =
        | Decrease
        | Increase

    /// Holds a channel volume envelope's configuration and current state.
    type Envelope =
        { InitialVolume: int
          Direction: EnvelopeDirection
          Period: int
          Timer: int
          Volume: int }

    /// Holds pulse channel 1 frequency sweep state.
    type Sweep =
        { Period: int
          Negate: bool
          Shift: int
          Timer: int
          ShadowFrequency: int
          Enabled: bool }

    /// Holds the state of a square-wave pulse channel.
    type PulseChannel =
        { Enabled: bool
          DacEnabled: bool
          Duty: int
          DutyStep: int
          LengthCounter: int
          LengthEnabled: bool
          Frequency: int
          Timer: int
          Envelope: Envelope
          Sweep: Sweep option }

    /// Holds the state of the programmable wave channel.
    type WaveChannel =
        { Enabled: bool
          DacEnabled: bool
          LengthCounter: int
          LengthEnabled: bool
          Frequency: int
          Timer: int
          Position: int
          OutputLevel: int }

    /// Holds the state of the noise channel.
    type NoiseChannel =
        { Enabled: bool
          DacEnabled: bool
          LengthCounter: int
          LengthEnabled: bool
          Timer: int
          Lfsr: uint16
          Envelope: Envelope }

    /// Holds complete deterministic APU state.
    type State =
        { FrameSequencerStep: int
          FrameSequencerCycles: int
          SkipNextFrameSequencerClock: bool
          SampleCycles: int64
          WaveSampleArea: int64
          WaveSampleCycles: int
          NoiseSampleArea: int64
          NoiseSampleCycles: int
          Pulse1: PulseChannel
          Pulse2: PulseChannel
          Wave: WaveChannel
          Noise: NoiseChannel
          PendingSamples: PendingSamples }

    /// Contains the serializable pending audio samples.
    type PendingSamplesSnapshot = { Samples: Sample[] }

    /// Contains complete serializable APU state.
    type StateSnapshot =
        { SnapshotFrameSequencerStep: int
          SnapshotFrameSequencerCycles: int
          SnapshotSkipNextFrameSequencerClock: bool
          SnapshotSampleCycles: int64
          SnapshotWaveSampleArea: int64
          SnapshotWaveSampleCycles: int
          SnapshotNoiseSampleArea: int64
          SnapshotNoiseSampleCycles: int
          SnapshotPulse1: PulseChannel
          SnapshotPulse2: PulseChannel
          SnapshotWave: WaveChannel
          SnapshotNoise: NoiseChannel
          SnapshotPendingSamples: PendingSamplesSnapshot }

    let private emptyPendingSamples () = { Buffer = Array.empty; Count = 0 }

    let private pendingSamplesFromSnapshot snapshot =
        let samples =
            if isNull snapshot.Samples then
                Array.empty
            else
                snapshot.Samples

        let capacity = max 2048 samples.Length
        let buffer = Array.zeroCreate<Sample> capacity
        System.Array.Copy(samples, buffer, samples.Length)

        { Buffer = buffer
          Count = samples.Length }

    let private appendSample sample pending =
        let buffer =
            if pending.Count < pending.Buffer.Length then
                pending.Buffer
            else
                let capacity =
                    if pending.Buffer.Length = 0 then
                        2048
                    else
                        pending.Buffer.Length * 2

                let next = Array.zeroCreate<Sample> capacity
                System.Array.Copy(pending.Buffer, next, pending.Buffer.Length)
                next

        buffer[pending.Count] <- sample

        { Buffer = buffer
          Count = pending.Count + 1 }

    let private emptyEnvelope =
        { InitialVolume = 0
          Direction = Decrease
          Period = 0
          Timer = 0
          Volume = 0 }

    let private emptyPulse =
        { Enabled = false
          DacEnabled = false
          Duty = 0
          DutyStep = 0
          LengthCounter = 0
          LengthEnabled = false
          Frequency = 0
          Timer = 0
          Envelope = emptyEnvelope
          Sweep = None }

    /// The APU state after hardware reset.
    let initial: State =
        { FrameSequencerStep = 0
          FrameSequencerCycles = 0
          SkipNextFrameSequencerClock = false
          SampleCycles = 0L
          WaveSampleArea = 0L
          WaveSampleCycles = 0
          NoiseSampleArea = 0L
          NoiseSampleCycles = 0
          Pulse1 = emptyPulse
          Pulse2 = emptyPulse
          Wave =
            { Enabled = false
              DacEnabled = false
              LengthCounter = 0
              LengthEnabled = false
              Frequency = 0
              Timer = 0
              Position = 0
              OutputLevel = 0 }
          Noise =
            { Enabled = false
              DacEnabled = false
              LengthCounter = 0
              LengthEnabled = false
              Timer = 0
              Lfsr = 0x7FFFus
              Envelope = emptyEnvelope }
          PendingSamples = emptyPendingSamples () }

    let internal snapshot (state: State) : StateSnapshot =
        { SnapshotFrameSequencerStep = state.FrameSequencerStep
          SnapshotFrameSequencerCycles = state.FrameSequencerCycles
          SnapshotSkipNextFrameSequencerClock = state.SkipNextFrameSequencerClock
          SnapshotSampleCycles = state.SampleCycles
          SnapshotWaveSampleArea = state.WaveSampleArea
          SnapshotWaveSampleCycles = state.WaveSampleCycles
          SnapshotNoiseSampleArea = state.NoiseSampleArea
          SnapshotNoiseSampleCycles = state.NoiseSampleCycles
          SnapshotPulse1 = state.Pulse1
          SnapshotPulse2 = state.Pulse2
          SnapshotWave = state.Wave
          SnapshotNoise = state.Noise
          SnapshotPendingSamples = { Samples = state.PendingSamples.Buffer[0 .. state.PendingSamples.Count - 1] } }

    let internal restore (snapshot: StateSnapshot) : State =
        { FrameSequencerStep = snapshot.SnapshotFrameSequencerStep
          FrameSequencerCycles = snapshot.SnapshotFrameSequencerCycles
          SkipNextFrameSequencerClock = snapshot.SnapshotSkipNextFrameSequencerClock
          SampleCycles = snapshot.SnapshotSampleCycles
          WaveSampleArea = snapshot.SnapshotWaveSampleArea
          WaveSampleCycles = snapshot.SnapshotWaveSampleCycles
          NoiseSampleArea = snapshot.SnapshotNoiseSampleArea
          NoiseSampleCycles = snapshot.SnapshotNoiseSampleCycles
          Pulse1 = snapshot.SnapshotPulse1
          Pulse2 = snapshot.SnapshotPulse2
          Wave = snapshot.SnapshotWave
          Noise = snapshot.SnapshotNoise
          PendingSamples = pendingSamplesFromSnapshot snapshot.SnapshotPendingSamples }

    let private bitSet bit value = value &&& (1uy <<< bit) <> 0uy

    let private envelopeFromNrx2 value =
        let initialVolume = int (value >>> 4)

        { InitialVolume = initialVolume
          Direction = if bitSet 3 value then Increase else Decrease
          Period = int (value &&& 0x07uy)
          Timer = int (value &&& 0x07uy)
          Volume = initialVolume }

    let private pulseTimer frequency = (2048 - frequency) * 4

    let private waveTimer frequency = (2048 - frequency) * 2

    let private noiseDivisors = [| 8; 16; 32; 48; 64; 80; 96; 112 |]

    let private noiseTimer nr43 =
        let divisor = noiseDivisors[int (nr43 &&& 0x07uy)]
        let shift = int (nr43 >>> 4)
        divisor <<< shift

    let private sweepFromNr10 value frequency : Sweep =
        let period = int ((value >>> 4) &&& 0x07uy)
        let shift = int (value &&& 0x07uy)

        { Period = period
          Negate = bitSet 3 value
          Shift = shift
          Timer = if period = 0 then 8 else period
          ShadowFrequency = frequency
          Enabled = period <> 0 || shift <> 0 }

    let private updatePulseFromRegisters
        hasSweep
        trigger
        nr10
        nr11
        nr12
        nr13
        nr14
        (pulse: PulseChannel)
        : PulseChannel =
        let frequency = int nr13 ||| ((int nr14 &&& 0x07) <<< 8)
        let dacEnabled = nr12 &&& 0xF8uy <> 0uy

        let lengthCounter =
            if trigger && pulse.LengthCounter = 0 then
                64
            else
                pulse.LengthCounter

        let next =
            { pulse with
                DacEnabled = dacEnabled
                Duty = int (nr11 >>> 6)
                LengthCounter = lengthCounter
                LengthEnabled = bitSet 6 nr14
                Frequency = frequency
                Envelope = if trigger then envelopeFromNrx2 nr12 else pulse.Envelope
                Sweep =
                    if hasSweep && trigger then
                        Some(sweepFromNr10 nr10 frequency)
                    elif hasSweep then
                        pulse.Sweep
                    else
                        None }

        if trigger && dacEnabled then
            { next with
                Enabled = true
                Timer = pulseTimer frequency
                DutyStep = 0 }
        elif not dacEnabled then
            { next with Enabled = false }
        else
            next

    let private updateWaveFromRegisters trigger nr30 _nr31 nr32 nr33 nr34 (wave: WaveChannel) : WaveChannel =
        let frequency = int nr33 ||| ((int nr34 &&& 0x07) <<< 8)
        let dacEnabled = bitSet 7 nr30

        let lengthCounter =
            if trigger && wave.LengthCounter = 0 then
                256
            else
                wave.LengthCounter

        let next =
            { wave with
                DacEnabled = dacEnabled
                LengthCounter = lengthCounter
                LengthEnabled = bitSet 6 nr34
                Frequency = frequency
                OutputLevel = int ((nr32 >>> 5) &&& 0x03uy) }

        if trigger && dacEnabled then
            { next with
                Enabled = true
                Timer = waveTimer frequency
                Position = 0 }
        elif not dacEnabled then
            { next with Enabled = false }
        else
            next

    let private updateNoiseFromRegisters trigger _nr41 nr42 nr43 nr44 (noise: NoiseChannel) : NoiseChannel =
        let dacEnabled = nr42 &&& 0xF8uy <> 0uy

        let lengthCounter =
            if trigger && noise.LengthCounter = 0 then
                64
            else
                noise.LengthCounter

        let next =
            { noise with
                DacEnabled = dacEnabled
                LengthCounter = lengthCounter
                LengthEnabled = bitSet 6 nr44
                Timer = noiseTimer nr43
                Envelope = if trigger then envelopeFromNrx2 nr42 else noise.Envelope }

        if trigger && dacEnabled then
            { next with
                Enabled = true
                Lfsr = 0x7FFFus }
        elif not dacEnabled then
            { next with Enabled = false }
        else
            next

    let private applyRegisters (io: byte[]) (state: State) : State =
        let nr52 = io[0x26]

        if nr52 &&& 0x80uy = 0uy then
            initial
        else
            { state with
                Pulse1 = updatePulseFromRegisters true false io[0x10] io[0x11] io[0x12] io[0x13] io[0x14] state.Pulse1
                Pulse2 = updatePulseFromRegisters false false 0uy io[0x16] io[0x17] io[0x18] io[0x19] state.Pulse2
                Wave = updateWaveFromRegisters false io[0x1A] io[0x1B] io[0x1C] io[0x1D] io[0x1E] state.Wave
                Noise = updateNoiseFromRegisters false io[0x20] io[0x21] io[0x22] io[0x23] state.Noise }

    // A single register write can only change its own channel: rebuilding the
    // other three channels from unchanged registers is idempotent, so skip it.
    // NR52 (power) still goes through the full applyRegisters path.
    let private applyRegister index (io: byte[]) (state: State) : State =
        if io[0x26] &&& 0x80uy = 0uy then
            initial
        elif index >= 0x10 && index <= 0x14 then
            { state with
                Pulse1 = updatePulseFromRegisters true false io[0x10] io[0x11] io[0x12] io[0x13] io[0x14] state.Pulse1 }
        elif index >= 0x16 && index <= 0x19 then
            { state with
                Pulse2 = updatePulseFromRegisters false false 0uy io[0x16] io[0x17] io[0x18] io[0x19] state.Pulse2 }
        elif index >= 0x1A && index <= 0x1E then
            { state with
                Wave = updateWaveFromRegisters false io[0x1A] io[0x1B] io[0x1C] io[0x1D] io[0x1E] state.Wave }
        elif index >= 0x20 && index <= 0x23 then
            { state with
                Noise = updateNoiseFromRegisters false io[0x20] io[0x21] io[0x22] io[0x23] state.Noise }
        elif index = 0x26 then
            applyRegisters io state
        else
            state

    let private clearTriggerBit index value =
        match index with
        | 0x14
        | 0x19
        | 0x1E
        | 0x23 -> value &&& 0x7Fuy
        | _ -> value

    // The Io array is mutated in place like the other bus byte arrays;
    // copying 128 bytes per APU register write was pure overhead.
    let private clearPoweredOffRegisters (io: byte[]) =
        for index in 0x10..0x25 do
            io[index] <- 0uy

        io[0x26] <- 0uy
        io

    let private audioRegister index = index >= 0x10 && index <= 0x25

    let private writeRegisterCore index value (io: byte[]) (state: State) : byte[] * State =
        if index = 0x26 && value &&& 0x80uy = 0uy then
            clearPoweredOffRegisters io, initial
        elif index <> 0x26 && audioRegister index && io[0x26] &&& 0x80uy = 0uy then
            io, state
        else
            let nextIo = io
            nextIo[index] <- clearTriggerBit index value

            let nextState =
                match index with
                | 0x11 ->
                    applyRegister
                        index
                        nextIo
                        { state with
                            Pulse1 =
                                { state.Pulse1 with
                                    LengthCounter = 64 - int (value &&& 0x3Fuy) } }
                | 0x16 ->
                    applyRegister
                        index
                        nextIo
                        { state with
                            Pulse2 =
                                { state.Pulse2 with
                                    LengthCounter = 64 - int (value &&& 0x3Fuy) } }
                | 0x1B ->
                    applyRegister
                        index
                        nextIo
                        { state with
                            Wave =
                                { state.Wave with
                                    LengthCounter = 256 - int value } }
                | 0x20 ->
                    applyRegister
                        index
                        nextIo
                        { state with
                            Noise =
                                { state.Noise with
                                    LengthCounter = 64 - int (value &&& 0x3Fuy) } }
                | 0x14 ->
                    applyRegister
                        index
                        nextIo
                        { state with
                            Pulse1 =
                                updatePulseFromRegisters
                                    true
                                    (bitSet 7 value)
                                    nextIo[0x10]
                                    nextIo[0x11]
                                    nextIo[0x12]
                                    nextIo[0x13]
                                    value
                                    state.Pulse1 }
                | 0x19 ->
                    applyRegister
                        index
                        nextIo
                        { state with
                            Pulse2 =
                                updatePulseFromRegisters
                                    false
                                    (bitSet 7 value)
                                    0uy
                                    nextIo[0x16]
                                    nextIo[0x17]
                                    nextIo[0x18]
                                    value
                                    state.Pulse2 }
                | 0x1E ->
                    applyRegister
                        index
                        nextIo
                        { state with
                            Wave =
                                updateWaveFromRegisters
                                    (bitSet 7 value)
                                    nextIo[0x1A]
                                    nextIo[0x1B]
                                    nextIo[0x1C]
                                    nextIo[0x1D]
                                    value
                                    state.Wave }
                | 0x23 ->
                    applyRegister
                        index
                        nextIo
                        { state with
                            Noise =
                                updateNoiseFromRegisters
                                    (bitSet 7 value)
                                    nextIo[0x20]
                                    nextIo[0x21]
                                    nextIo[0x22]
                                    value
                                    state.Noise }
                | _ -> applyRegister index nextIo state

            nextIo[0x26] <-
                if nextIo[0x26] &&& 0x80uy = 0uy then
                    0uy
                else
                    let channelBits =
                        (if nextState.Pulse1.Enabled then 0x01uy else 0uy)
                        ||| (if nextState.Pulse2.Enabled then 0x02uy else 0uy)
                        ||| (if nextState.Wave.Enabled then 0x04uy else 0uy)
                        ||| (if nextState.Noise.Enabled then 0x08uy else 0uy)

                    0xF0uy ||| channelBits

            nextIo, nextState

    let private statusRegisterCore (io: byte[]) (state: State) =
        if io[0x26] &&& 0x80uy = 0uy then
            0uy
        else
            let channelBits =
                (if state.Pulse1.Enabled then 0x01uy else 0uy)
                ||| (if state.Pulse2.Enabled then 0x02uy else 0uy)
                ||| (if state.Wave.Enabled then 0x04uy else 0uy)
                ||| (if state.Noise.Enabled then 0x08uy else 0uy)

            0xF0uy ||| channelBits

    /// Copies all generated samples that have not yet been drained.
    let pendingSamples (state: State) =
        let samples = Array.zeroCreate<Sample> state.PendingSamples.Count
        System.Array.Copy(state.PendingSamples.Buffer, samples, state.PendingSamples.Count)
        samples

    let internal clearPendingSamples (state: State) =
        { state with
            PendingSamples = { state.PendingSamples with Count = 0 } }

    let private clockLengthPulse (channel: PulseChannel) : PulseChannel =
        if channel.Enabled && channel.LengthEnabled && channel.LengthCounter > 0 then
            let lengthCounter = channel.LengthCounter - 1

            { channel with
                LengthCounter = lengthCounter
                Enabled = lengthCounter <> 0 }
        else
            channel

    let private clockLengthWave (channel: WaveChannel) : WaveChannel =
        if channel.Enabled && channel.LengthEnabled && channel.LengthCounter > 0 then
            let lengthCounter = channel.LengthCounter - 1

            { channel with
                LengthCounter = lengthCounter
                Enabled = lengthCounter <> 0 }
        else
            channel

    let private clockLengthNoise (channel: NoiseChannel) : NoiseChannel =
        if channel.Enabled && channel.LengthEnabled && channel.LengthCounter > 0 then
            let lengthCounter = channel.LengthCounter - 1

            { channel with
                LengthCounter = lengthCounter
                Enabled = lengthCounter <> 0 }
        else
            channel

    let private clockEnvelope (envelope: Envelope) : Envelope =
        if envelope.Period = 0 then
            envelope
        else
            let timer = envelope.Timer - 1

            if timer > 0 then
                { envelope with Timer = timer }
            else
                let volumeDelta =
                    match envelope.Direction with
                    | Increase -> 1
                    | Decrease -> -1

                let nextVolume = envelope.Volume + volumeDelta

                let volume =
                    if nextVolume < 0 || nextVolume > MaxVolume then
                        envelope.Volume
                    else
                        nextVolume

                { envelope with
                    Timer = envelope.Period
                    Volume = volume }

    let private clockSweep (channel: PulseChannel) : PulseChannel =
        match channel.Sweep with
        | None -> channel
        | Some sweep when channel.Enabled && sweep.Enabled ->
            let timer = sweep.Timer - 1

            if timer > 0 then
                { channel with
                    Sweep = Some { sweep with Timer = timer } }
            else
                let calculate frequency =
                    let delta = frequency >>> sweep.Shift

                    if sweep.Negate then
                        frequency - delta
                    else
                        frequency + delta

                let nextFrequency = calculate sweep.ShadowFrequency

                let reloadedSweep =
                    { sweep with
                        Timer = if sweep.Period = 0 then 8 else sweep.Period }

                if nextFrequency < 0 || nextFrequency > 2047 then
                    { channel with
                        Enabled = false
                        Sweep = Some reloadedSweep }
                elif sweep.Shift <> 0 then
                    let nextSweep =
                        { reloadedSweep with
                            ShadowFrequency = nextFrequency }

                    if calculate nextFrequency > 2047 then
                        { channel with
                            Enabled = false
                            Sweep = Some nextSweep }
                    else
                        { channel with
                            Frequency = nextFrequency
                            Timer = pulseTimer nextFrequency
                            Sweep = Some nextSweep }
                else
                    { channel with
                        Sweep = Some reloadedSweep }
        | _ -> channel

    let private clockFrameSequencer (state: State) : State =
        let nextStep = (state.FrameSequencerStep + 1) &&& 0x07

        let shouldClockLength =
            state.FrameSequencerStep = 0
            || state.FrameSequencerStep = 2
            || state.FrameSequencerStep = 4
            || state.FrameSequencerStep = 6

        let shouldClockSweep = state.FrameSequencerStep = 2 || state.FrameSequencerStep = 6
        let shouldClockEnvelope = state.FrameSequencerStep = 7

        let pulse1 =
            state.Pulse1
            |> (if shouldClockLength then clockLengthPulse else id)
            |> (if shouldClockSweep then clockSweep else id)

        let pulse2 = state.Pulse2 |> (if shouldClockLength then clockLengthPulse else id)

        { state with
            FrameSequencerStep = nextStep
            Pulse1 =
                { pulse1 with
                    Envelope =
                        if shouldClockEnvelope then
                            clockEnvelope pulse1.Envelope
                        else
                            pulse1.Envelope }
            Pulse2 =
                { pulse2 with
                    Envelope =
                        if shouldClockEnvelope then
                            clockEnvelope pulse2.Envelope
                        else
                            pulse2.Envelope }
            Wave =
                if shouldClockLength then
                    clockLengthWave state.Wave
                else
                    state.Wave
            Noise =
                let noise =
                    if shouldClockLength then
                        clockLengthNoise state.Noise
                    else
                        state.Noise

                { noise with
                    Envelope =
                        if shouldClockEnvelope then
                            clockEnvelope noise.Envelope
                        else
                            noise.Envelope } }

    let private clockDivApuEvent (state: State) =
        if state.SkipNextFrameSequencerClock then
            { state with
                SkipNextFrameSequencerClock = false }
        else
            clockFrameSequencer state

    let private skipNextFrameSequencerClockCore (state: State) =
        { state with
            SkipNextFrameSequencerClock = true }

    let private resetDivCore divider (io: byte[]) (state: State) =
        if io[0x26] &&& 0x80uy = 0uy then
            initial
        else
            let clocked =
                if divider &&& 0x1000us <> 0us then
                    clockDivApuEvent state
                else
                    state

            { clocked with
                FrameSequencerCycles = 0 }

    let private dutyPatterns =
        [| [| 0; 0; 0; 0; 0; 0; 0; 1 |]
           [| 1; 0; 0; 0; 0; 0; 0; 1 |]
           [| 1; 0; 0; 0; 0; 1; 1; 1 |]
           [| 0; 1; 1; 1; 1; 1; 1; 0 |] |]

    let private tickPulse cycles (channel: PulseChannel) : PulseChannel =
        if not channel.Enabled then
            channel
        else
            let mutable timer = channel.Timer - cycles
            let mutable dutyStep = channel.DutyStep

            while timer <= 0 do
                timer <- timer + pulseTimer channel.Frequency
                dutyStep <- (dutyStep + 1) &&& 0x07

            { channel with
                Timer = timer
                DutyStep = dutyStep }

    let private waveOutputUnitsAt (io: byte[]) (channel: WaveChannel) position =
        if not channel.Enabled || not channel.DacEnabled || channel.OutputLevel = 0 then
            0
        else
            let sampleByte = io[0x30 + (position / 2)]

            let sample =
                if position &&& 1 = 0 then
                    int (sampleByte >>> 4)
                else
                    int (sampleByte &&& 0x0Fuy)

            let shifted =
                match channel.OutputLevel with
                | 1 -> sample
                | 2 -> sample >>> 1
                | _ -> sample >>> 2

            2 * shifted - 15

    let private tickWave cycles (io: byte[]) (channel: WaveChannel) : struct (WaveChannel * int64) =
        if not channel.Enabled then
            struct (channel, 0L)
        else
            let mutable remaining = cycles
            let mutable timer = channel.Timer
            let mutable position = channel.Position
            let mutable area = 0L

            while remaining > 0 do
                let span = min remaining timer

                area <- area + int64 (waveOutputUnitsAt io channel position) * int64 span
                timer <- timer - span
                remaining <- remaining - span

                if timer = 0 then
                    timer <- waveTimer channel.Frequency
                    position <- (position + 1) &&& 0x1F

            struct ({ channel with
                        Timer = timer
                        Position = position },
                    area)

    let private tickNoise cycles nr43 (channel: NoiseChannel) : struct (NoiseChannel * int64) =
        if not channel.Enabled then
            struct (channel, 0L)
        else
            let mutable remaining = cycles
            let mutable timer = channel.Timer
            let mutable lfsr = channel.Lfsr
            let mutable area = 0L
            let period = noiseTimer nr43
            let widthMode = bitSet 3 nr43

            while remaining > 0 do
                let span = min remaining timer

                let amplitude =
                    if lfsr &&& 0x0001us = 0us then
                        channel.Envelope.Volume
                    else
                        -channel.Envelope.Volume

                area <- area + int64 amplitude * int64 span
                timer <- timer - span
                remaining <- remaining - span

                if timer = 0 then
                    timer <- period
                    let feedback = (lfsr &&& 0x0001us) ^^^ ((lfsr >>> 1) &&& 0x0001us)
                    lfsr <- (lfsr >>> 1) ||| (feedback <<< 14)

                    if widthMode then
                        lfsr <- (lfsr &&& ~~~0x0040us) ||| (feedback <<< 6)

            struct ({ channel with
                        Timer = timer
                        Lfsr = lfsr },
                    area)

    let private pulseOutput (channel: PulseChannel) =
        if not channel.Enabled || not channel.DacEnabled then
            0.0f
        else
            let bit = dutyPatterns[channel.Duty][channel.DutyStep]

            if bit = 0 then
                -single channel.Envelope.Volume / single MaxVolume
            else
                single channel.Envelope.Volume / single MaxVolume

    let private waveOutput (io: byte[]) (channel: WaveChannel) =
        single (waveOutputUnitsAt io channel channel.Position) / 15.0f

    let private waveCycleAverage (io: byte[]) (channel: WaveChannel) =
        let mutable units = 0

        for position in 0..31 do
            units <- units + waveOutputUnitsAt io channel position

        single units / (32.0f * 15.0f)

    let private waveAboveNyquist (channel: WaveChannel) =
        let periodCycles = waveTimer channel.Frequency * 32
        2L * int64 Hardware.DmgClockHz >= int64 SampleRate * int64 periodCycles

    let private noiseOutput (channel: NoiseChannel) =
        if not channel.Enabled || not channel.DacEnabled then
            0.0f
        else if channel.Lfsr &&& 0x0001us = 0us then
            single channel.Envelope.Volume / single MaxVolume
        else
            -single channel.Envelope.Volume / single MaxVolume

    let private mixSample channel3 channel4 (io: byte[]) pulse1 pulse2 =
        let nr50 = io[0x24]
        let nr51 = io[0x25]
        let leftVolume = single ((int (nr50 >>> 4) &&& 0x07) + 1) / 8.0f
        let rightVolume = single ((int nr50 &&& 0x07) + 1) / 8.0f
        let channel1 = pulseOutput pulse1
        let channel2 = pulseOutput pulse2

        let left =
            ((if nr51 &&& 0x10uy <> 0uy then channel1 else 0.0f)
             + (if nr51 &&& 0x20uy <> 0uy then channel2 else 0.0f)
             + (if nr51 &&& 0x40uy <> 0uy then channel3 else 0.0f)
             + (if nr51 &&& 0x80uy <> 0uy then channel4 else 0.0f))
            * 0.25f
            * leftVolume

        let right =
            ((if nr51 &&& 0x01uy <> 0uy then channel1 else 0.0f)
             + (if nr51 &&& 0x02uy <> 0uy then channel2 else 0.0f)
             + (if nr51 &&& 0x04uy <> 0uy then channel3 else 0.0f)
             + (if nr51 &&& 0x08uy <> 0uy then channel4 else 0.0f))
            * 0.25f
            * rightVolume

        { Left = left; Right = right }

    module private RegisterIo =
        let write = writeRegisterCore
        let status = statusRegisterCore

    module private FrameSequencer =
        let skipNextClock = skipNextFrameSequencerClockCore
        let resetDivider = resetDivCore


    /// Applies one write to an audio register and returns updated register and APU state.
    let writeRegister index value io state = RegisterIo.write index value io state

    let internal statusRegister io state = RegisterIo.status io state

    let internal skipNextFrameSequencerClock state = FrameSequencer.skipNextClock state

    let internal resetDiv divider io state =
        FrameSequencer.resetDivider divider io state

    /// Advances channel state and sample generation by the specified hardware cycles.
    let tick cycles (io: byte[]) (state: State) =
        if io[0x26] &&& 0x80uy = 0uy then
            initial
        else
            // The chunk loop runs once per output sample (~800/frame), so it
            // keeps scalar state in locals and only materializes a State
            // record at frame-sequencer events and on return, instead of
            // copying the whole state (and channel records) every chunk.
            let mutable frameSequencerStep = state.FrameSequencerStep
            let mutable frameSequencerCycles = state.FrameSequencerCycles
            let mutable skipNextClock = state.SkipNextFrameSequencerClock
            let mutable sampleCycles = state.SampleCycles
            let mutable waveSampleArea = state.WaveSampleArea
            let mutable waveSampleCycles = state.WaveSampleCycles
            let mutable noiseSampleArea = state.NoiseSampleArea
            let mutable noiseSampleCycles = state.NoiseSampleCycles
            let mutable pulse1 = state.Pulse1
            let mutable pulse2 = state.Pulse2
            let mutable wave = state.Wave
            let mutable noise = state.Noise
            let mutable pendingSamples = state.PendingSamples
            let mutable remaining = cycles

            let buildState () : State =
                { FrameSequencerStep = frameSequencerStep
                  FrameSequencerCycles = frameSequencerCycles
                  SkipNextFrameSequencerClock = skipNextClock
                  SampleCycles = sampleCycles
                  WaveSampleArea = waveSampleArea
                  WaveSampleCycles = waveSampleCycles
                  NoiseSampleArea = noiseSampleArea
                  NoiseSampleCycles = noiseSampleCycles
                  Pulse1 = pulse1
                  Pulse2 = pulse2
                  Wave = wave
                  Noise = noise
                  PendingSamples = pendingSamples }

            while remaining > 0 do
                let sampleUnitsRemaining = int64 Hardware.DmgClockHz - sampleCycles

                let cyclesUntilSample =
                    int ((sampleUnitsRemaining + int64 SampleRate - 1L) / int64 SampleRate)

                let chunk = min remaining cyclesUntilSample

                // Frame sequencer advance for this chunk (events are rare:
                // one per 8192 cycles, chunks are at most ~88 cycles).
                frameSequencerCycles <- frameSequencerCycles + chunk

                while frameSequencerCycles >= FrameSequencerPeriodCycles do
                    frameSequencerCycles <- frameSequencerCycles - FrameSequencerPeriodCycles
                    let sequenced = clockDivApuEvent (buildState ())
                    frameSequencerStep <- sequenced.FrameSequencerStep
                    skipNextClock <- sequenced.SkipNextFrameSequencerClock
                    pulse1 <- sequenced.Pulse1
                    pulse2 <- sequenced.Pulse2
                    wave <- sequenced.Wave
                    noise <- sequenced.Noise

                let struct (nextWave, waveArea) = tickWave chunk io wave
                let struct (nextNoise, noiseArea) = tickNoise chunk io[0x22] noise
                wave <- nextWave
                noise <- nextNoise
                pulse1 <- tickPulse chunk pulse1
                pulse2 <- tickPulse chunk pulse2
                sampleCycles <- sampleCycles + int64 chunk * int64 SampleRate
                waveSampleArea <- waveSampleArea + waveArea
                waveSampleCycles <- waveSampleCycles + chunk
                noiseSampleArea <- noiseSampleArea + noiseArea
                noiseSampleCycles <- noiseSampleCycles + chunk
                remaining <- remaining - chunk

                if sampleCycles >= int64 Hardware.DmgClockHz then
                    let channel3 =
                        if waveSampleCycles = 0 then waveOutput io wave
                        elif waveAboveNyquist wave then waveCycleAverage io wave
                        else single waveSampleArea / single waveSampleCycles / 15.0f

                    let channel4 =
                        if noiseSampleCycles = 0 then
                            noiseOutput noise
                        else
                            single noiseSampleArea / single noiseSampleCycles / single MaxVolume

                    sampleCycles <- sampleCycles - int64 Hardware.DmgClockHz
                    waveSampleArea <- 0L
                    waveSampleCycles <- 0
                    noiseSampleArea <- 0L
                    noiseSampleCycles <- 0

                    pendingSamples <- appendSample (mixSample channel3 channel4 io pulse1 pulse2) pendingSamples

            buildState ()
