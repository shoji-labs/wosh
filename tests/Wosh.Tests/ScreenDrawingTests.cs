using System.Text;
using ShojiTty.Terminal;
using Xunit;

namespace Wosh.Tests;

/// <summary>What wosh needs of ShojiTty: a screen that can be drawn over any older one.</summary>
public class ScreenDrawingTests
{
    private const int Rows = 6, Columns = 30, NoHistory = 0;
    private const string Escape = "\u001b";

    private const string Prompt = "PS C:\\> ";
    private const string ColouredText = Escape + "[31;1mred" + Escape + "[0m plain " + Escape + "[48;2;10;20;30mrgb" + Escape + "[0m";
    private const string WideText = "漢字 é ─┤";
    private const string FullScreenProgram = Escape + "[?1049h" + Escape + "[?1h" + Escape + "=" + Escape + "[?2004h" + Escape + "[?1004h" + Escape + "[?1003h" + Escape + "[?1006h" + "menu";
    private const string HiddenCursor = Escape + "[?25l" + "working";
    private const string FullOfText = "one\r\ntwo\r\nthree\r\nfour\r\nfive\r\nsix\r\nseven";

    public static TheoryData<string, string> EveryPairOfScreens()
    {
        string[] screens = ["", Prompt, ColouredText, WideText, FullScreenProgram, HiddenCursor, FullOfText];
        var pairs = new TheoryData<string, string>();
        foreach (var older in screens)
        {
            foreach (var newer in screens)
            {
                pairs.Add(older, newer);
            }
        }

        return pairs;
    }

    [Theory]
    [MemberData(nameof(EveryPairOfScreens))]
    public void A_screen_drawn_over_an_older_one_leaves_nothing_of_it(string older, string newer)
    {
        var server = Showing(newer);
        var client = Showing(older);

        Write(client, ScreenDrawing.Of(server));

        Assert.Equal(server.Text(), client.Text());
        Assert.Equal(server.Cursor, client.Cursor);
        Assert.Equal(server.CursorVisible, client.CursorVisible);
        Assert.Equal(server.AlternateScreen, client.AlternateScreen);
        Assert.Equal(server.ApplicationCursorKeys, client.ApplicationCursorKeys);
        Assert.Equal(server.ApplicationKeypad, client.ApplicationKeypad);
        Assert.Equal(server.BracketedPaste, client.BracketedPaste);
        Assert.Equal(server.WantsFocus, client.WantsFocus);
        Assert.Equal(server.Mouse, client.Mouse);
        // Its colours too: drawn from the client, the screen is the same.
        Assert.Equal(server.FormattedWithModes(), client.FormattedWithModes());
    }

    private static ScreenModel Showing(string output)
    {
        var screen = new ScreenModel(Rows, Columns, NoHistory);
        Write(screen, output);
        return screen;
    }

    private static void Write(ScreenModel screen, string output) => screen.Write(Encoding.UTF8.GetBytes(output));
}
