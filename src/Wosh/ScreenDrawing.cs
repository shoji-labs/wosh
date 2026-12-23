using ShojiTty.Terminal;

namespace Wosh;

/// <summary>Draws a screen on a terminal that may be showing any older one.</summary>
public static class ScreenDrawing
{
    // ShojiTty's FormattedWithModes only turns modes on: it draws on a fresh
    // terminal. A mosh client's keeps an older screen's modes, so they are
    // turned off first. Belongs in ShojiTty, which owns the terminal's bytes.
    private const string ModesOff =
        "\u001b[?1049l" + // the alternate screen
        "\u001b[?1l\u001b>" + // application cursor keys and keypad
        "\u001b[?2004l\u001b[?1004l" + // bracketed paste, focus reports
        "\u001b[?1000l\u001b[?1002l\u001b[?1003l\u001b[?1006l"; // mouse reports

    public static string Of(ScreenModel screen) => ModesOff + screen.FormattedWithModes();
}
