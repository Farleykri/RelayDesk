[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'terminal-screen'
$fixtureSource = Join-Path $testRoot 'TerminalFixture.cs'
$fixtureBinary = Join-Path $testRoot 'TerminalFixture.exe'

try {
    @'
using System;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RelayDesk;

internal static class TerminalFixture
{
    private const string Esc = "\u001b";

    [STAThread]
    public static int Main()
    {
        try
        {
            CursorAddressedPages();
            ScrollingAndCapture();
            EditingAndRegions();
            StylesAndUnicode();
            AlternateAndStrings();
            PromptFreshness();
            RenderControl();
            Console.WriteLine("RelayDesk terminal screen and rendering checks passed.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Feed(TerminalScreen screen, string text) { screen.Append(text, null); }

    private static void CursorAddressedPages()
    {
        var screen = new TerminalScreen();
        Feed(screen, "5420.1 # ");
        var capture = screen.BeginCapture();
        string firstPage = Esc + "[2J" + Esc + "[HPort:   " + Esc + "[3;1HDescription: first port" +
            Esc + "[2;1HLink: Active" + Esc + "[1;9H50" + Esc + "[4;1HPress <SPACE> to continue or <Q> to quit:";
        Feed(screen, firstPage);
        string output = screen.GetCaptureText(capture);
        Assert(output.Contains("Port:   50"), "A first page written with cursor addresses lost its port heading.");
        Assert(output.IndexOf("Port:   50", StringComparison.Ordinal) < output.IndexOf("Link: Active", StringComparison.Ordinal) &&
            output.IndexOf("Link: Active", StringComparison.Ordinal) < output.IndexOf("Description", StringComparison.Ordinal),
            "Cursor-addressed rows were not captured in screen order.");
        Assert(screen.TextBeforeCursor == "Press <SPACE> to continue or <Q> to quit:", "The current pager prompt did not follow the cursor.");
        capture.Dispose();
        string frozen = screen.GetCaptureText(capture);
        var next = screen.BeginCapture();
        Feed(screen, Esc + "[2J" + Esc + "[HPort:   52\r\nLink: Active\r\n5420.2 # ");
        output = screen.GetCaptureText(next);
        Assert(output.Contains("Port:   52") && !output.Contains("Port:   50"), "A new page repeated the previous page's rows.");
        Assert(screen.GetCaptureText(capture) == frozen, "A disposed page capture changed with later terminal output.");
        next.Dispose();

        var whole = new TerminalScreen();
        var fragmented = new TerminalScreen();
        Feed(whole, firstPage);
        foreach (char character in firstPage) Feed(fragmented, character.ToString());
        Assert(whole.GetTranscript() == fragmented.GetTranscript(), "Fragmented VT sequences changed the rendered page.");
        Feed(fragmented, "tail residue" + Esc + "[4;9H");
        fragmented.TrimAfterCursor();
        Assert(fragmented.GetScreenText().Split('\n')[3] == "Press <S", "Prompt residue after the cursor was not trimmed.");
    }

    private static void ScrollingAndCapture()
    {
        var screen = new TerminalScreen(16, 3, 2);
        var capture = screen.BeginCapture();
        Feed(screen, "one\r\ntwo\r\nthree\r\nfour\r\nfive\r\nsix");
        string output = screen.GetCaptureText(capture);
        Assert(output == "one\ntwo\nthree\nfour\nfive\nsix", "A capture lost or repeated lines across screen scrolling.");
        Assert(screen.GetTranscript() == "two\nthree\nfour\nfive\nsix", "Scrollback did not retain its bounded newest lines.");
        capture.Dispose();
        var bounded = screen.BeginCapture(12);
        Feed(screen, "\r\nlong output crosses limit\r\nmore output\r\neven more");
        Assert(screen.GetCaptureText(bounded).Contains("[Output truncated by RelayDesk.]"), "Capture limits were not reported.");
        bounded.Dispose();

        var wrapped = new TerminalScreen(4, 3);
        Feed(wrapped, "12345678X");
        Assert(wrapped.GetScreenText() == "1234\n5678\nX", "Automatic wrapping did not preserve fixed-width rows.");
        Feed(wrapped, Esc + "[?7l" + Esc + "[3;4HYZ");
        Assert(wrapped.GetScreenText().EndsWith("X  Z", StringComparison.Ordinal), "Disabling automatic wrap did not keep writes at the right margin.");
    }

    private static void EditingAndRegions()
    {
        var screen = new TerminalScreen(16, 5);
        Feed(screen, "abcdef" + Esc + "[1;3H" + Esc + "[2@XY");
        Assert(screen.GetScreenText() == "abXYcdef", "Insert-character editing did not shift existing cells.");
        Feed(screen, Esc + "[1;3H" + Esc + "[2P");
        Assert(screen.GetScreenText() == "abcdef", "Delete-character editing did not close the gap.");
        Feed(screen, Esc + "[1;4H" + Esc + "[K");
        Assert(screen.GetScreenText() == "abc", "Erase-to-end changed the wrong cells.");
        Feed(screen, Esc + "[2J" + Esc + "[1;1Hheader" + Esc + "[2;1Hone" + Esc + "[3;1Htwo" +
            Esc + "[4;1Hthree" + Esc + "[5;1Hfooter" + Esc + "[2;4r" + Esc + "[4;1H" + Esc + "D");
        string[] rows = screen.GetScreenText().Split('\n');
        Assert(rows[0] == "header" && rows[1] == "two" && rows[2] == "three" && rows[3] == "" && rows[4] == "footer",
            "A scrolling region modified rows outside its boundaries.");
        Feed(screen, Esc + "[2;1H" + Esc + "[Linserted");
        rows = screen.GetScreenText().Split('\n');
        Assert(rows[1] == "inserted" && rows[2] == "two" && rows[3] == "three", "Insert-line editing did not stay in the scrolling region.");
        Feed(screen, Esc + "[2;1H" + Esc + "[M");
        rows = screen.GetScreenText().Split('\n');
        Assert(rows[1] == "two" && rows[2] == "three" && rows[4] == "footer", "Delete-line editing modified the wrong rows.");
        Feed(screen, Esc + "[1;4H" + Esc + "7" + Esc + "[5;8H" + Esc + "8!");
        Assert(screen.GetScreenText().StartsWith("hea!er", StringComparison.Ordinal), "Save/restore cursor did not restore its row and column.");
    }

    private static void StylesAndUnicode()
    {
        var screen = new TerminalScreen(32, 4);
        Feed(screen, Esc + "[31;44;1mR" + Esc + "[38;5;196mP" + Esc + "[38;2;12;34;56mT" + Esc + "[0mN");
        TerminalCell[] cells = screen.GetDisplayRows()[0].Cells;
        Assert(cells[0].Foreground == TerminalScreen.Palette(1) && cells[0].Background == TerminalScreen.Palette(4) && cells[0].Bold,
            "Basic foreground/background or bold attributes were lost.");
        Assert(cells[1].Foreground == unchecked((int)0xffff0000), "A 256-color palette index was rendered incorrectly.");
        Assert(cells[2].Foreground == unchecked((int)0xff0c2238), "A truecolor foreground was rendered incorrectly.");
        Assert(!cells[3].Bold && cells[3].Background != cells[0].Background, "SGR reset did not restore default attributes.");
        Feed(screen, "\r\nA\u754Ce\u0301\U0001F600Z");
        Assert(screen.CursorColumn == 7 && screen.TextBeforeCursor == "A\u754Ce\u0301\U0001F600Z", "Wide or combining Unicode cells lost their text or cursor width.");
        var fragmented = new TerminalScreen(32, 4);
        foreach (char character in "\U0001F600") Feed(fragmented, character.ToString());
        Assert(fragmented.TextBeforeCursor == "\U0001F600" && fragmented.CursorColumn == 2, "A split surrogate pair was not retained across input chunks.");
        Feed(fragmented, "\r\n" + Esc + "(0lqk" + Esc + "(B");
        Assert(fragmented.GetScreenText().Contains("\u250C\u2500\u2510"), "DEC line-drawing characters were not mapped.");
    }

    private static void AlternateAndStrings()
    {
        var screen = new TerminalScreen(32, 4);
        Feed(screen, "main# ");
        var capture = screen.BeginCapture();
        Feed(screen, Esc + "[?1049h" + Esc + "[2;4Heditor" + Esc + "[?25l");
        Assert(screen.IsAlternateScreen && screen.GetScreenText().Contains("editor") && !screen.CursorVisible, "Alternate-screen state was not entered.");
        Feed(screen, Esc + "[?1049l");
        Assert(!screen.IsAlternateScreen && screen.TextBeforeCursor == "main# " && screen.GetScreenText() == "main#",
            "Leaving the alternate screen did not restore the original terminal.");
        Assert(screen.GetCaptureText(capture).Contains("editor"), "Alternate-screen output disappeared from the command capture.");
        capture.Dispose();
        Feed(screen, Esc + "]2;switch terminal\u0007" + Esc + "]52;c;ignored clipboard payload" + Esc + "\\");
        Assert(screen.WindowTitle == "switch terminal" && !screen.GetTranscript().Contains("clipboard"), "OSC title or ignored clipboard handling was incorrect.");
        Feed(screen, Esc + "Pignored control string" + Esc + "\\" + Esc + "[?1h" + Esc + "[?2004h");
        Assert(!screen.GetTranscript().Contains("ignored") && screen.ApplicationCursorKeys && screen.BracketedPaste,
            "Control strings or input modes were not handled correctly.");
    }

    private static void PromptFreshness()
    {
        var screen = new TerminalScreen(32, 4);
        Feed(screen, "5420.1 # ");
        long originalRow = screen.CursorLineVersion;
        long originalScreen = screen.Version;
        Feed(screen, Esc + "[?25l" + Esc + "[?25h" + Esc + "[31m" + Esc + "[0m");
        Assert(screen.Version > originalScreen && screen.CursorLineVersion == originalRow && screen.TextBeforeCursor == "5420.1 # ",
            "Decorative VT traffic incorrectly counted as new prompt text.");
        Feed(screen, Esc + "[2;1Hbackground status" + Esc + "[1;10H");
        Assert(screen.CursorLineVersion == originalRow, "A write to another row incorrectly refreshed the unchanged prompt row.");
        Feed(screen, "\r" + Esc + "[K5420.2 # ");
        Assert(screen.CursorLineVersion > originalRow && screen.TextBeforeCursor == "5420.2 # ",
            "A real prompt redraw did not advance the current-row revision.");
    }

    private static void RenderControl()
    {
        var screen = new TerminalScreen(48, 8);
        Feed(screen, Esc + "[1;32mRelayDesk terminal" + Esc + "[0m\r\nPort: 50\r\n" +
            Esc + "[38;2;100;190;250mLink: Active" + Esc + "[0m\r\n5420 # ");
        var view = new TerminalView();
        view.UpdateScreen(screen);
        view.Measure(new Size(640, 220));
        view.Arrange(new Rect(0, 0, 640, 220));
        view.UpdateLayout();
        var image = new RenderTargetBitmap(640, 220, 96, 96, PixelFormats.Pbgra32);
        image.Render(view);
        var pixels = new byte[640 * 220 * 4];
        image.CopyPixels(pixels, 640 * 4, 0);
        Assert(pixels.Any(value => value != 0) && view.Text.Contains("Link: Active"), "The colored WPF terminal did not render its screen.");
    }
}
'@ | Set-Content -LiteralPath $fixtureSource -Encoding UTF8

    & (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /target:exe /platform:x64 /langversion:5 /warnaserror+ "/out:$fixtureBinary" `
        "/reference:$(Join-Path $wpf 'WindowsBase.dll')" `
        "/reference:$(Join-Path $wpf 'PresentationCore.dll')" `
        "/reference:$(Join-Path $wpf 'PresentationFramework.dll')" `
        "/reference:$(Join-Path $framework 'System.Xaml.dll')" `
        /reference:System.Security.dll /reference:System.Web.Extensions.dll `
        (Join-Path $project 'src\TerminalScreen.cs') (Join-Path $project 'src\TerminalView.cs') (Join-Path $project 'src\TerminalSearchWindow.cs') `
        (Join-Path $project 'src\Platform.cs') (Join-Path $project 'src\AppLock.cs') (Join-Path $project 'src\WindowsHello.cs') $fixtureSource
    if ($LASTEXITCODE -ne 0) { throw 'Terminal fixture compilation failed.' }
    & $fixtureBinary
    if ($LASTEXITCODE -ne 0) { throw 'Terminal screen checks failed.' }
}
finally {
    Remove-RelayDeskTestDirectory $testRoot
}
