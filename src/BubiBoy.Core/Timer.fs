namespace BubiBoy.Core

/// Models the divider and programmable timer hardware.
module Timer =
    /// Holds internal timer state that is not directly memory mapped.
    [<Struct>]
    type State =
        { Divider: uint16
          ReloadDelay: int option }

    /// Contains the memory-mapped registers consumed and produced by a timer tick.
    [<Struct>]
    type Registers =
        { Div: byte
          Tima: byte
          Tma: byte
          Tac: byte
          InterruptFlags: byte }

    /// Contains the timer state and register values after a tick or register write.
    [<Struct>]
    type TickResult = { State: State; Registers: Registers }

    /// The timer state after hardware reset.
    let initial = { Divider = 0us; ReloadDelay = None }

    let private timerEnabled tac = tac &&& 0x04uy <> 0uy

    let private selectedBit tac =
        match tac &&& 0x03uy with
        | 0x00uy -> 9
        | 0x01uy -> 3
        | 0x02uy -> 5
        | _ -> 7

    let private timerSignal divider tac =
        timerEnabled tac && (divider &&& (1us <<< selectedBit tac)) <> 0us

    let internal div state = byte (state.Divider >>> 8)

    let private incrementTima state registers =
        if state.ReloadDelay.IsSome then
            struct (state, registers)
        elif registers.Tima = 0xFFuy then
            struct ({ state with ReloadDelay = Some 4 }, { registers with Tima = 0uy })
        else
            struct (state,
                    { registers with
                        Tima = registers.Tima + 1uy })

    let private advanceReload state registers =
        match state.ReloadDelay with
        | None -> struct (state, registers)
        | Some 1 ->
            struct ({ state with ReloadDelay = None },
                    { registers with
                        Tima = registers.Tma
                        InterruptFlags = Interrupt.request Interrupt.TimerBit registers.InterruptFlags })
        | Some cycles ->
            struct ({ state with
                        ReloadDelay = Some(cycles - 1) },
                    registers)

    /// Resets DIV and applies the timer's falling-edge increment behavior.
    let resetDiv state registers =
        let oldSignal = timerSignal state.Divider registers.Tac
        let reset = { state with Divider = 0us }

        if oldSignal then
            let struct (state, registers) = incrementTima reset registers

            { State = state
              Registers = { registers with Div = 0uy } }
        else
            { State = reset
              Registers = { registers with Div = 0uy } }

    /// Writes TIMA, cancelling a pending reload that has not completed.
    let writeTima value state registers =
        { State = { state with ReloadDelay = None }
          Registers = { registers with Tima = value } }

    /// Writes TAC and applies the timer's falling-edge increment behavior.
    let writeTac value state registers =
        let tac = value &&& 0x07uy
        let oldSignal = timerSignal state.Divider registers.Tac
        let newSignal = timerSignal state.Divider tac
        let registers = { registers with Tac = tac }

        if oldSignal && not newSignal then
            let struct (state, registers) = incrementTima state registers
            { State = state; Registers = registers }
        else
            { State = state; Registers = registers }

    let private tickCoreLoop cycles state registers =
        let mutable currentState = state
        let mutable currentRegisters = registers
        let mutable reloaded = false

        for _ in 1..cycles do
            // Pattern match instead of `= Some 1`: constructing the option
            // value for comparison allocated on every cycle.
            match currentState.ReloadDelay with
            | Some 1 -> reloaded <- true
            | _ -> ()

            let struct (stateAfterReload, registersAfterReload) =
                advanceReload currentState currentRegisters

            let oldSignal = timerSignal stateAfterReload.Divider registersAfterReload.Tac
            let divider = stateAfterReload.Divider + 1us
            let newSignal = timerSignal divider registersAfterReload.Tac

            currentState <-
                { stateAfterReload with
                    Divider = divider }

            currentRegisters <- registersAfterReload

            if oldSignal && not newSignal then
                let struct (incrementedState, incrementedRegisters) =
                    incrementTima currentState currentRegisters

                currentState <- incrementedState
                currentRegisters <- incrementedRegisters

        struct ({ State = currentState
                  Registers =
                    { currentRegisters with
                        Div = div currentState } },
                reloaded)

    // Fast path for one machine cycle (cycles <= 4), which is how the bus
    // advances the timer. The selected divider bit has a period of at least
    // 16 cycles, so at most one falling edge can occur in the span, and a
    // reload scheduled by an overflow in the span cannot complete within it.
    // That makes the per-cycle loop collapsible into direct arithmetic while
    // preserving the exact cycle at which TIMA increments, reloads, and the
    // timer interrupt is requested. Longer spans keep the loop above.
    let private tickCore cycles state registers =
        let delayIsValid =
            match state.ReloadDelay with
            | None -> true
            | Some delay -> delay >= 1

        if cycles < 0 || cycles > 4 || not delayIsValid then
            tickCoreLoop cycles state registers
        else
            let divider = int state.Divider
            let tac = registers.Tac

            // 0-based cycle offset of the falling edge, or -1 when the timer
            // is disabled. The edge occurs when the divider increments past
            // a value whose low (selectedBit + 1) bits are all set.
            let edgeOffset =
                if timerEnabled tac then
                    let period = 1 <<< (selectedBit tac + 1)
                    (period - 1 - (divider % period) + period) % period
                else
                    -1

            let hasEdge = edgeOffset >= 0 && edgeOffset < cycles
            let edgeCycle = edgeOffset + 1
            let mutable tima = registers.Tima
            let mutable interruptFlags = registers.InterruptFlags
            let mutable reloadDelay = state.ReloadDelay
            let mutable reloaded = false

            match state.ReloadDelay with
            | Some delay when delay <= cycles ->
                reloaded <- true
                tima <- registers.Tma
                interruptFlags <- Interrupt.request Interrupt.TimerBit interruptFlags
                reloadDelay <- None
            | Some delay -> reloadDelay <- Some(delay - cycles)
            | None -> ()

            if hasEdge then
                // An edge before the reload completes is suppressed; an edge
                // in the same cycle the reload completes increments from TMA.
                let suppressed =
                    match state.ReloadDelay with
                    | Some delay -> edgeCycle < delay
                    | None -> false

                if not suppressed then
                    if tima = 0xFFuy then
                        tima <- 0uy
                        reloadDelay <- Some(4 - (cycles - edgeCycle))
                    else
                        tima <- tima + 1uy

            let newDivider = uint16 (divider + cycles)

            struct ({ State =
                        { Divider = newDivider
                          ReloadDelay = reloadDelay }
                      Registers =
                        { registers with
                            Div = byte (newDivider >>> 8)
                            Tima = tima
                            InterruptFlags = interruptFlags } },
                    reloaded)

    /// Advances the timer by the specified number of CPU cycles.
    let tick cycles state registers =
        let struct (result, _) = tickCore cycles state registers
        result

    let internal tickWithReload cycles state registers = tickCore cycles state registers
