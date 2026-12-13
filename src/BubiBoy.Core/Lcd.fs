namespace BubiBoy.Core

/// Models LCD scanline timing and mode transitions.
module Lcd =
    /// Identifies the current LCD controller mode.
    type Mode =
        | HBlank
        | VBlank
        | OamSearch
        | Transfer

    /// Holds the current LCD timing and STAT interrupt signal state.
    [<Struct>]
    type State =
        { Line: byte
          DotCounter: int
          Mode: Mode
          StatSignal: bool }

    /// The number of hardware cycles in one scanline.
    [<Literal>]
    let CyclesPerLine = 456

    /// The total number of visible and vertical-blank lines in one frame.
    [<Literal>]
    let LinesPerFrame = 154

    /// The LCD state after hardware reset.
    let initial =
        { Line = 0uy
          DotCounter = 0
          Mode = OamSearch
          StatSignal = false }

    let internal modeBits mode =
        match mode with
        | HBlank -> 0uy
        | VBlank -> 1uy
        | OamSearch -> 2uy
        | Transfer -> 3uy

    let private modeFor line dotCounter =
        if line >= 144 then VBlank
        elif dotCounter < 80 then OamSearch
        elif dotCounter < 252 then Transfer
        else HBlank

    let internal resetLine state =
        { state with
            Line = 0uy
            DotCounter = 0
            Mode = OamSearch
            StatSignal = false }

    let internal disabled state =
        { state with
            Line = 0uy
            DotCounter = 0
            Mode = HBlank
            StatSignal = false }

    /// Advances LCD timing by the specified number of hardware cycles.
    let tick cycles state =
        let totalDots = state.DotCounter + cycles

        // The bus advances the LCD one machine cycle at a time, so the
        // common cases cross at most one scanline boundary. Avoid integer
        // division for those; longer spans keep the general formula.
        let line, dotCounter =
            if totalDots < CyclesPerLine then
                int state.Line, totalDots
            elif totalDots < 2 * CyclesPerLine then
                let nextLine = int state.Line + 1

                (if nextLine >= LinesPerFrame then
                     nextLine - LinesPerFrame
                 else
                     nextLine),
                totalDots - CyclesPerLine
            else
                let advancedLines = totalDots / CyclesPerLine
                (int state.Line + advancedLines) % LinesPerFrame, totalDots % CyclesPerLine

        { Line = byte line
          DotCounter = dotCounter
          Mode = modeFor line dotCounter
          StatSignal = state.StatSignal }
