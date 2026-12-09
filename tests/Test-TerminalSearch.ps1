$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'terminal-search'
$source = Join-Path $testRoot 'TerminalSearchFixture.cs'
$binary = Join-Path $testRoot 'TerminalSearchFixture.exe'
@'
using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RelayDesk;

internal static class TerminalSearchFixture
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static int assertions;
    [STAThread]
    public static int Main(string[] args)
    {
        Platform.DataDirectoryOverride = args[0];
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(delegate(object sender, RoutedEventArgs unused)
        {
            var window = sender as Window;
            if (window is TerminalSearchWindow) { window.Opacity = 0; window.ShowInTaskbar = false; window.Left = -20000; }
        }));
        var view = new TerminalView();
        var owner = new Window { Content = view, Width = 360, Height = 140, ShowActivated = false, ShowInTaskbar = false, Opacity = 0, Left = -20000, Top = -20000, WindowStartupLocation = WindowStartupLocation.Manual };
        try
        {
            owner.Show(); Pump();
            var screen = new TerminalScreen(8, 4, 8);
            screen.Append("Alpha alpha ALPHA\r\n", null); view.UpdateScreen(screen); Pump();
            typeof(TerminalView).GetField("selectionStart", Flags).SetValue(view, 0);
            typeof(TerminalView).GetField("selectionEnd", Flags).SetValue(view, 5);
            string selected = view.SelectedText;
            ((MenuItem)view.ContextMenu.Items[2]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var search = application.Windows.OfType<TerminalSearchWindow>().Single();
            var query = (TextBox)Find(search, "TerminalSearchQuery");
            var matchCase = (CheckBox)Find(search, "TerminalSearchMatchCase");
            var next = (Button)Find(search, "TerminalSearchNext");
            var previous = (Button)Find(search, "TerminalSearchPrevious");
            query.Text = "alpha";
            Check(view.SearchCount == 3 && view.SearchIndex == 0, "Case-insensitive search did not find all wrapped matches.");
            Check(((TextBlock)Find(search, "TerminalSearchCount")).Text == "1 of 3 matches", "Search count did not identify the current match.");
            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Check(view.SearchIndex == 1, "Next did not advance the match.");
            previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Check(view.SearchIndex == 2, "Previous did not wrap around.");
            matchCase.IsChecked = true; Check(view.SearchCount == 1, "Match case did not distinguish differently cased text.");
            Check(view.SelectedText == selected, "Searching changed the user's selection.");
            query.Text = "alpha ALPHA"; Check(view.SearchCount == 1, "Search could not cross a soft-wrapped row.");
            Check(view.Text.Contains("Alpha") && view.FontSize == 14, "Search changed terminal text or font size.");
            view.OpenSearch(); Check(application.Windows.OfType<TerminalSearchWindow>().Count() == 1, "Opening Find twice created duplicate search windows.");
            int terminalKeys = 0; view.PreviewKeyDown += delegate { terminalKeys++; };
            var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(query), 0, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            query.RaiseEvent(key); Check(key.Handled && terminalKeys == 0, "Search navigation forwarded Enter to the terminal.");

            screen = new TerminalScreen(4, 4, 4); screen.Append("abc\u754cd", null); view.UpdateScreen(screen); query.Text = "c\u754c";
            Check(view.SearchCount == 1 && Highlight(view, 2) == 2 && Highlight(view, 4) == 2 && Highlight(view, 5) == 2, "Wide-glyph wrapping or cell highlighting was incorrect.");
            screen = new TerminalScreen(8, 4, 4); screen.Append("e\u0301 \ud83d\ude00 \u754c", null); view.UpdateScreen(screen); query.Text = "e\u0301";
            Check(view.SearchCount == 1 && Highlight(view, 0) == 2 && Highlight(view, 1) == 0, "Combining-character highlighting did not map to its rendered cell.");
            query.Text = "\ud83d\ude00"; Check(view.SearchCount == 1 && Highlight(view, 2) == 2 && Highlight(view, 3) == 2, "Surrogate-pair search did not cover the wide glyph.");
            screen = new TerminalScreen(4, 4, 4); screen.Append("abcd\r\nef", null); view.UpdateScreen(screen); query.Text = "de";
            Check(view.SearchCount == 0, "Search joined full-width rows separated by an explicit newline.");
            screen = new TerminalScreen(16, 4, 4); screen.Append("visible \u001b[8mhidden\u001b[0m", null); view.UpdateScreen(screen); query.Text = "hidden";
            Check(view.SearchCount == 0, "Search exposed concealed terminal cells.");

            screen = new TerminalScreen(12, 4, 20);
            for (int index = 0; index < 16; index++) screen.Append("row" + index + " target\r\n", null);
            view.UpdateScreen(screen); query.Text = "row14"; Pump(); view.UpdateLayout(); Pump();
            Check(view.SearchCount == 1 && view.VerticalOffset > 0, "Find did not scroll to an offscreen match.");
            double offset = view.VerticalOffset;
            screen.Append("new output\r\n", null); view.UpdateScreen(screen);
            Check(Highlight(view, 0) == 0 && view.SearchPending, "Output updates retained stale search highlights.");
            WaitForSearch(view); Check(Math.Abs(view.VerticalOffset - offset) < view.FontSize, "Incoming output scrolled away from the search position: " + offset + " -> " + view.VerticalOffset + ".");
            query.Text = "target"; Check(view.SearchCount > 1, "Search omitted retained scrollback.");
            screen.Append("\u001b[3J\u001b[2J\u001b[Hreplacement", null); view.UpdateScreen(screen); WaitForSearch(view);
            Check(view.SearchCount == 0 && view.SearchIndex == -1 && !next.IsEnabled, "Clearing retained output left stale matches or enabled navigation.");
            screen.Append("\u001b[?1049halternate", null); view.UpdateScreen(screen); query.Text = "alternate"; Check(view.SearchCount == 1, "Alternate screen was not searchable.");
            screen.Append("\u001b[?1049l", null); view.UpdateScreen(screen); WaitForSearch(view); Check(view.SearchCount == 0, "Returning from the alternate screen retained its match.");
            screen = new TerminalScreen(8, 2, 1); screen.Append("unique\r\n", null); view.UpdateScreen(screen); query.Text = "unique";
            for (int index = 0; index < 8; index++) screen.Append("later\r\n", null);
            view.UpdateScreen(screen); WaitForSearch(view); Check(view.SearchCount == 0, "Scrollback truncation retained a removed match.");

            screen = new TerminalScreen(8, 3); screen.Append("abcdEFGHijk", null); view.UpdateScreen(screen); query.Text = "Hijk"; Check(view.SearchCount == 1, "Soft-wrap metadata was missing before erase.");
            screen.Append("\u001b[1;1H\u001b[2K", null); view.UpdateScreen(screen); WaitForSearch(view); Check(view.SearchCount == 0, "Erasing a wrapped row left a stale match.");
            var image = new RenderTargetBitmap(360, 140, 96, 96, PixelFormats.Pbgra32); image.Render(view);
            var plain = new byte[360 * 140 * 4]; image.CopyPixels(plain, 360 * 4, 0);
            query.Text = "ijk"; view.UpdateLayout(); Pump();
            var highlighted = new RenderTargetBitmap(360, 140, 96, 96, PixelFormats.Pbgra32); highlighted.Render(view);
            var marked = new byte[plain.Length]; highlighted.CopyPixels(marked, 360 * 4, 0);
            Check(!plain.SequenceEqual(marked), "A found match did not change the rendered highlight.");
            owner.Close(); Pump(); Check(!search.IsVisible && view.SearchCount == 0, "Closing the terminal owner left its Find window or highlights alive.");

            AppLock.InitializeDesktop(); AppLock.Configure("", "synthetic-search-master-password", false, 0, false);
            var lockedView = new TerminalView(); var lockedOwner = new Window { Content = lockedView, ShowActivated = false, ShowInTaskbar = false, Opacity = 0, Left = -20000 };
            lockedOwner.Show(); lockedView.UpdateScreen(screen); lockedView.OpenSearch();
            var sensitive = application.Windows.OfType<TerminalSearchWindow>().Single();
            ((TextBox)Find(sensitive, "TerminalSearchQuery")).Text = "ijk";
            AppLock.Lock(); Pump(); Check(!sensitive.IsVisible && lockedView.SearchCount == 0, "App lock did not close and clear terminal search.");
            bool denied = false; try { lockedView.OpenSearch(); } catch (InvalidOperationException) { denied = true; }
            Check(denied, "Find could be opened while RelayDesk was locked."); lockedOwner.Close();
            Console.WriteLine("RelayDesk terminal search: " + assertions + " Unicode, wrap, navigation, update, renderer and lock checks passed.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { AppLock.DisposeDesktop(); foreach (Window window in application.Windows.Cast<Window>().ToArray()) window.Close(); application.Shutdown(); }
    }
    private static int Highlight(TerminalView view, int cell) { return (int)typeof(TerminalView).GetMethod("SearchHighlight", Flags).Invoke(view, new object[] { cell }); }
    private static void WaitForSearch(TerminalView view) { var timer = Stopwatch.StartNew(); while (view.SearchPending && timer.ElapsedMilliseconds < 3000) { Pump(); Thread.Sleep(10); } Pump(); Check(!view.SearchPending, "Search updates did not settle."); }
    private static void Pump() { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate { frame.Continue = false; })); Dispatcher.PushFrame(frame); }
    private static DependencyObject Find(DependencyObject value, string id) { if (AutomationProperties.GetAutomationId(value) == id) return value; foreach (object child in LogicalTreeHelper.GetChildren(value)) { var item = child as DependencyObject; if (item != null) { var found = Find(item, id); if (found != null) return found; } } return null; }
    private static void Check(bool condition, string message) { assertions++; if (!condition) throw new InvalidOperationException(message); }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
try {
    & (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /target:exe /platform:x64 /langversion:5 /warnaserror+ "/out:$binary" `
        "/reference:$wpf\WindowsBase.dll" "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\PresentationFramework.dll" "/reference:$framework\System.Xaml.dll" `
        /reference:System.Security.dll /reference:System.Web.Extensions.dll `
        (Join-Path $project 'src\TerminalScreen.cs') (Join-Path $project 'src\TerminalView.cs') (Join-Path $project 'src\TerminalSearchWindow.cs') `
        (Join-Path $project 'src\Platform.cs') (Join-Path $project 'src\AppLock.cs') (Join-Path $project 'src\WindowsHello.cs') $source
    if ($LASTEXITCODE -ne 0) { throw 'Terminal search fixture compilation failed.' }
    & $binary $testRoot
    if ($LASTEXITCODE -ne 0) { throw 'Terminal search checks failed.' }
}
finally { Remove-RelayDeskTestDirectory $testRoot }
