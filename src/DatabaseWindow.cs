using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace RelayDesk
{
    internal sealed class DatabaseWindow : Window
    {
        private readonly ComboBox engine = new ComboBox { ItemsSource = new[] { "SQLite", "PostgreSQL", "MySQL" }, SelectedIndex = 0 };
        private readonly ComboBox driver = new ComboBox();
        private readonly TextBox host = new TextBox(), port = new TextBox(), database = new TextBox(), user = new TextBox(), certificate = new TextBox();
        private readonly PasswordBox password = new PasswordBox();
        private readonly CheckBox changes = new CheckBox { Content = "Allow changes (confirm each statement)", Foreground = Brushes.WhiteSmoke, Margin = new Thickness(10, 6, 0, 0) };
        private readonly TextBox sql = new TextBox { Text = "SELECT 1 AS connected", AcceptsReturn = true, AcceptsTab = true, FontFamily = new FontFamily("Consolas"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 90 };
        private readonly DataGrid results = new DataGrid { IsReadOnly = true, AutoGenerateColumns = true, CanUserAddRows = false, EnableRowVirtualization = true, EnableColumnVirtualization = true };
        private readonly TextBlock status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        private readonly TextBlock help = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4) };
        private readonly StackPanel connection = new StackPanel();
        private readonly StackPanel serverFields = new StackPanel();
        private readonly Button run = new Button { Content = "Run SQL" }, schema = new Button { Content = "Browse schema" }, cancel = new Button { Content = "Cancel", IsEnabled = false };
        private readonly Button browse = new Button { Content = "Choose SQLite file...", HorizontalAlignment = HorizontalAlignment.Left };
        private readonly Button drivers = new Button { Content = "Get official ODBC driver", HorizontalAlignment = HorizontalAlignment.Left };
        private CancellationTokenSource operation;
        private bool closed;

        internal DatabaseWindow()
        {
            AppLock.EnsureAccess();
            Title = "Database workspace - RelayDesk"; Width = 1040; Height = 780; MinWidth = 820; MinHeight = 620;
            Background = new SolidColorBrush(Color.FromRgb(19, 29, 38)); Foreground = Brushes.WhiteSmoke;
            var root = new Grid { Margin = new Thickness(16) }; Content = root;
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) }); root.ColumnDefinitions.Add(new ColumnDefinition());
            var settingsScroll = new ScrollViewer { Content = connection, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 14, 0) }; root.Children.Add(settingsScroll);
            Add(connection, "Database engine", engine, "DatabaseEngine");
            Add(connection, "Database name / SQLite file", database, "DatabaseName");
            connection.Children.Add(browse); connection.Children.Add(serverFields);
            Add(serverFields, "64-bit Unicode ODBC driver", driver, "DatabaseDriver"); serverFields.Children.Add(drivers);
            Add(serverFields, "Hostname (TLS certificate name)", host, "DatabaseHost");
            Add(serverFields, "Port", port, "DatabasePort"); Add(serverFields, "Username", user, "DatabaseUser");
            Add(serverFields, "Password (kept in this window only)", password, "DatabasePassword");
            Add(serverFields, "CA certificate file (optional)", certificate, "DatabaseCertificate");
            connection.Children.Add(help);
            var workspace = new Grid(); Grid.SetColumn(workspace, 1); root.Children.Add(workspace);
            workspace.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            workspace.RowDefinitions.Add(new RowDefinition { Height = new GridLength(170) });
            workspace.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            workspace.RowDefinitions.Add(new RowDefinition());
            workspace.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            workspace.Children.Add(new TextBlock { Text = "SQL query", FontSize = 18, Margin = new Thickness(0, 0, 0, 8) });
            Grid.SetRow(sql, 1); workspace.Children.Add(sql); AutomationProperties.SetAutomationId(sql, "DatabaseSql");
            var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 8) };
            foreach (Button button in new[] { run, schema, cancel }) { button.Padding = new Thickness(12, 5, 12, 5); button.Margin = new Thickness(0, 0, 6, 0); buttons.Children.Add(button); }
            buttons.Children.Add(changes); Grid.SetRow(buttons, 2); workspace.Children.Add(buttons);
            Grid.SetRow(results, 3); workspace.Children.Add(results); Grid.SetRow(status, 4); workspace.Children.Add(status);
            AutomationProperties.SetAutomationId(run, "DatabaseRun"); AutomationProperties.SetAutomationId(schema, "DatabaseSchema");
            AutomationProperties.SetAutomationId(cancel, "DatabaseCancel"); AutomationProperties.SetAutomationId(changes, "DatabaseAllowChanges");
            AutomationProperties.SetAutomationId(results, "DatabaseResults"); AutomationProperties.SetAutomationId(status, "DatabaseStatus");
            run.Click += async delegate { await Execute(false); }; schema.Click += async delegate { await Execute(true); };
            cancel.Click += delegate { if (operation != null) { operation.Cancel(); status.Text = "Cancel requested. Waiting for the database operation to stop."; } };
            browse.Click += delegate
            {
                string access = AppLock.CaptureAccess();
                var picker = new Microsoft.Win32.OpenFileDialog { Title = "Open SQLite database", Filter = "SQLite databases|*.db;*.sqlite;*.sqlite3|All files|*.*", CheckFileExists = true };
                if (picker.ShowDialog(this) == true) { AppLock.EnsureAccess(access); database.Text = picker.FileName; }
            };
            drivers.Click += delegate
            {
                AppLock.EnsureAccess();
                string url = (string)engine.SelectedItem == "PostgreSQL" ? "https://odbc.postgresql.org/" : "https://dev.mysql.com/downloads/connector/odbc/";
                try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception error) { status.Text = error.Message; }
            };
            engine.SelectionChanged += delegate { ConfigureEngine(); };
            Closed += delegate { closed = true; password.Clear(); sql.Clear(); results.ItemsSource = null; if (operation != null) operation.Cancel(); };
            ConfigureEngine();
        }

        private void ConfigureEngine()
        {
            bool local = (string)engine.SelectedItem == "SQLite";
            serverFields.Visibility = local ? Visibility.Collapsed : Visibility.Visible; browse.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
            changes.IsChecked = false; password.Clear(); results.ItemsSource = null;
            port.Text = (string)engine.SelectedItem == "MySQL" ? "3306" : "5432";
            driver.ItemsSource = DatabaseSettings.Drivers((string)engine.SelectedItem); driver.SelectedIndex = driver.Items.Count == 0 ? -1 : 0;
            help.Text = local ? "Open an existing local database. Queries are read-only by default. No connection or query runs until you choose Run SQL or Browse schema." :
                "Requires a matching 64-bit ODBC driver. TLS verifies the server certificate and hostname. Use a database account with the permissions you need. Connections open only for each request; passwords are never saved.";
            status.Text = "Ready. Limits: 1,000 rows, 128 columns, 4 KiB per cell and 4 million result characters. Login timeout: 15 seconds; query timeout: 30 seconds. ODBC drivers control timeout and cancellation support.";
        }

        private async Task Execute(bool browseSchema)
        {
            if (operation != null || closed) return;
            string access; DatabaseSettings settings; string statement; bool readOnly = browseSchema || changes.IsChecked != true;
            try
            {
                access = AppLock.CaptureAccess(); int number = 0;
                if ((string)engine.SelectedItem != "SQLite" && !Int32.TryParse(port.Text, out number)) throw new ArgumentException("Enter a valid database port.");
                settings = new DatabaseSettings { Engine = (string)engine.SelectedItem, Driver = (string)driver.SelectedItem, Host = host.Text.Trim(), Port = number,
                    Database = database.Text.Trim(), User = user.Text, Password = password.Password, Certificate = certificate.Text.Trim() };
                statement = DatabaseClient.ValidateSql(browseSchema ? DatabaseClient.SchemaSql(settings.Engine) : sql.Text, readOnly);
                if (!readOnly && MessageBox.Show(this, "Execute this statement with changes allowed? Successful changes are committed.\n\n" + statement,
                    "Confirm database statement", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                AppLock.EnsureAccess(access);
            }
            catch (Exception error) { status.Text = error.Message; return; }
            var source = new CancellationTokenSource(); operation = source;
            connection.IsEnabled = run.IsEnabled = schema.IsEnabled = changes.IsEnabled = sql.IsEnabled = false; cancel.IsEnabled = true;
            status.Text = "Running..."; results.ItemsSource = null;
            try
            {
                DatabaseResult result = await Task.Run(() => DatabaseClient.Execute(settings, statement, readOnly, source.Token, access));
                if (closed) return; AppLock.EnsureAccess(access); source.Token.ThrowIfCancellationRequested();
                results.ItemsSource = result.Table.DefaultView;
                status.Text = result.Table.Columns.Count == 0 ? "Completed. Affected rows: " + result.Affected + "." :
                    "Returned " + result.Table.Rows.Count + " rows" + (result.Truncated ? " (limit reached)" : "") + ".";
            }
            catch (OperationCanceledException) { if (!closed) status.Text = "Canceled. Check the database before retrying a change; cancellation may race with completion."; }
            catch (Exception error)
            {
                if (!closed)
                {
                    string message = error.Message;
                    if (!String.IsNullOrEmpty(settings.Password)) message = message.Replace(settings.Password, "[redacted]");
                    status.Text = message.Length > 2000 ? message.Substring(0, 2000) : message;
                }
            }
            finally
            {
                settings.Password = ""; operation = null; source.Dispose();
                if (!closed) { connection.IsEnabled = run.IsEnabled = schema.IsEnabled = changes.IsEnabled = sql.IsEnabled = true; cancel.IsEnabled = false; }
            }
        }

        private static void Add(Panel panel, string label, Control field, string id)
        {
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 10, 0, 3) });
            field.Padding = new Thickness(5); AutomationProperties.SetAutomationId(field, id); panel.Children.Add(field);
        }
    }
}
