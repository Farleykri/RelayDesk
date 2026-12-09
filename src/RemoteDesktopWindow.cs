using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace RelayDesk
{
    internal static class RemoteDesktopLauncher
    {
        internal static ProcessStartInfo Create(string protocol, string address, int port, string viewer)
        {
            address = (address ?? "").Trim();
            IPAddress ip;
            bool ipv6 = IPAddress.TryParse(address, out ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
            if ((!ipv6 && !Regex.IsMatch(address, @"\A(?=.{1,253}\z)[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?(?:\.[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)*\.?\z")) || port < 1 || port > 65535)
                throw new ArgumentException("Enter a hostname or IP address and a port from 1 to 65535.");
            if (ipv6) address = "[" + ip.ToString() + "]";
            if (protocol == "RDP")
                return new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "mstsc.exe"), "/v:" + address + ":" + port + " /prompt") { UseShellExecute = false };
            if (protocol != "VNC") throw new ArgumentException("Choose RDP or VNC.");
            viewer = Path.GetFullPath(viewer ?? "");
            if (!File.Exists(viewer) || !String.Equals(Path.GetFileName(viewer), "vncviewer.exe", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose an installed TigerVNC vncviewer.exe.");
            return new ProcessStartInfo(viewer, address + "::" + port) { UseShellExecute = false };
        }

        internal static string FindVnc()
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "TigerVNC", "vncviewer.exe");
            return File.Exists(path) ? path : "";
        }
    }

    internal sealed class RemoteDesktopWindow : Window
    {
        private readonly ComboBox protocol = new ComboBox { ItemsSource = new[] { "RDP", "VNC" }, SelectedIndex = 0 };
        private readonly TextBox address = new TextBox();
        private readonly TextBox port = new TextBox { Text = "3389" };
        private readonly TextBox viewer = new TextBox { Text = RemoteDesktopLauncher.FindVnc() };
        private readonly TextBlock status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };

        internal RemoteDesktopWindow()
        {
            AppLock.EnsureAccess();
            Title = "Remote desktop - RelayDesk"; Width = 540; Height = 460; MinWidth = 460; MinHeight = 400;
            Background = new SolidColorBrush(Color.FromRgb(19, 29, 38)); Foreground = Brushes.WhiteSmoke;
            var panel = new StackPanel { Margin = new Thickness(20) }; Content = panel;
            Add(panel, "Protocol", protocol, "RemoteDesktopProtocol");
            Add(panel, "Hostname or IP address", address, "RemoteDesktopAddress");
            Add(panel, "Port", port, "RemoteDesktopPort");
            Add(panel, "TigerVNC viewer (VNC only)", viewer, "RemoteDesktopViewer");
            var browse = new Button { Content = "Choose viewer...", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 10) };
            browse.Click += delegate
            {
                string access = AppLock.CaptureAccess();
                var picker = new Microsoft.Win32.OpenFileDialog { Title = "Select TigerVNC viewer", Filter = "TigerVNC viewer|vncviewer.exe", CheckFileExists = true };
                if (picker.ShowDialog(this) == true) { AppLock.EnsureAccess(access); viewer.Text = picker.FileName; }
            };
            panel.Children.Add(browse);
            panel.Children.Add(new TextBlock { Text = "Opens a separate native client. Sign in there. RelayDesk's app lock does not lock or close that client.", TextWrapping = TextWrapping.Wrap });
            var connect = new Button { Content = "Connect", Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(16, 6, 16, 6) };
            AutomationProperties.SetAutomationId(connect, "RemoteDesktopConnect");
            connect.Click += delegate
            {
                try
                {
                    string access = AppLock.CaptureAccess(); int number;
                    if (!Int32.TryParse(port.Text, out number)) throw new ArgumentException("Enter a valid port.");
                    ProcessStartInfo start = RemoteDesktopLauncher.Create((string)protocol.SelectedItem, address.Text, number, viewer.Text);
                    AppLock.EnsureAccess(access);
                    using (Process process = Process.Start(start)) { }
                    status.Text = "Opened the native viewer. Connection and authentication status are shown there.";
                }
                catch (Exception error) { status.Text = error.Message; }
            };
            protocol.SelectionChanged += delegate { port.Text = (string)protocol.SelectedItem == "RDP" ? "3389" : "5900"; viewer.IsEnabled = browse.IsEnabled = (string)protocol.SelectedItem == "VNC"; };
            viewer.IsEnabled = browse.IsEnabled = false;
            panel.Children.Add(connect); panel.Children.Add(status);
        }

        private static void Add(Panel panel, string label, Control field, string id)
        {
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 8, 0, 3) });
            AutomationProperties.SetAutomationId(field, id); field.Padding = new Thickness(5); panel.Children.Add(field);
        }
    }
}
