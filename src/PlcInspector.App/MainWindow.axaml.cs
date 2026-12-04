using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PlcInspector.Core.Diagnostics;
using PlcInspector.Core.Modbus;
using PlcInspector.Core.Siemens;
using PlcInspector.Core.Simulation;
using S7.Net;

namespace PlcInspector.App;

public partial class MainWindow : Window
{
    private const int MaxFrameHistory = 100;
    private readonly EmbeddedModbusSimulator _simulator = new();
    private readonly ModbusTcpSession _modbusSession = new();
    private readonly S7LiveSession _s7Session = new();
    private readonly DiagnosticLogBuffer _logBuffer = new(maxEntries: 500);
    private readonly DispatcherTimer _pollTimer;
    private readonly List<Border> _bitLedBorders = [];
    private readonly List<TextBlock> _bitLedValues = [];
    private readonly ObservableCollection<ModbusFrameCapture> _frameLog = [];

    private bool _isPolling;
    private bool _terminalVisible = true;
    private string _portBeforeSim = "502";
    private DbAnalysisReport? _lastDbReport;

    public MainWindow()
    {
        InitializeComponent();
        BuildBitLedStrip();
        FrameLogGrid.ItemsSource = _frameLog;

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _pollTimer.Tick += async (_, _) => await PollModbusOnceAsync();

        Log(DiagnosticSeverity.Info, "APP", "PlcInspector initialized — default Modbus TCP target 127.0.0.1:502 (FC01–FC16 ready).");

        // Preload sample TIA Portal .db so Tab 3 is useful immediately on launch
        DbSourceBox.Text = TiaDbAnalyzer.SampleProcessDbSource;
        RunDbAnalysis();

        Opened += OnWindowOpened;
        Closing += async (_, _) =>
        {
            _pollTimer.Stop();
            _modbusSession.Dispose();
            _s7Session.Dispose();
            await _simulator.StopAsync();
        };
    }

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(Program.DemoScreenshotPath))
            return;

        try
        {
            StartSimulatorInternal();
            await Task.Delay(250);
            await EnsureModbusConnectedAsync("127.0.0.1", _simulator.BoundPort);

            // Showcase real persistent session: FC05 coil write, FC16 Float32 CDAB write, and FC03 poll
            var w1 = await _modbusSession.WriteSingleCoilAsync(1, 1, true);
            RecordModbusFrame(w1.Frame, "MODBUS");

            var w2 = await _modbusSession.WriteFloat32Async(1, 12, 84.50f, EndianOrder.Cdab);
            RecordModbusFrame(w2.Frame, "MODBUS");

            await PollModbusOnceAsync();

            if (ModbusGrid.ItemsSource is IReadOnlyList<RegisterInspectionRow> rows && rows.Count > 6)
            {
                ModbusGrid.SelectedIndex = 6;
                UpdateBitLeds(rows[6]);
            }

            await Task.Delay(300);
            RenderWindowToPng(Program.DemoScreenshotPath);
        }
        finally
        {
            _pollTimer.Stop();
            _modbusSession.Disconnect();
            await _simulator.StopAsync();
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown();
        }
    }

    private void RenderWindowToPng(string outputPath)
    {
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var pixelSize = new PixelSize((int)Math.Ceiling(Bounds.Width), (int)Math.Ceiling(Bounds.Height));
        using var rtb = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
        rtb.Render(this);
        rtb.Save(outputPath);
    }

    private void Log(DiagnosticSeverity severity, string source, string message)
    {
        _logBuffer.Append(severity, source, message);
        RefreshTerminalView();
    }

    private void RecordModbusFrame(ModbusFrameCapture frame, string source)
    {
        _frameLog.Insert(0, frame);
        while (_frameLog.Count > MaxFrameHistory)
            _frameLog.RemoveAt(_frameLog.Count - 1);

        _logBuffer.Append(
            frame.IsSuccess ? DiagnosticSeverity.Ok : DiagnosticSeverity.Error,
            source,
            $"{frame.Operation} — {frame.Summary} ({frame.RoundTripMs} ms)");

        if (frame.TxHex != "—")
            _logBuffer.Append(DiagnosticSeverity.Tx, source, frame.TxHex);
        if (frame.RxHex != "—")
            _logBuffer.Append(DiagnosticSeverity.Rx, source, frame.RxHex);

        RefreshTerminalView();
    }

    private string ActiveTerminalFilter() => TerminalFilterBox?.SelectedIndex switch
    {
        1 => "ERRORS",
        2 => "TXRX",
        3 => "MODBUS",
        4 => "S7",
        5 => "TIA-DB",
        _ => "ALL"
    };

    private void RefreshTerminalView()
    {
        if (DiagnosticTerminalBox is null) return;

        TermOkBadge.Text = $"OK: {_logBuffer.OkCount}";
        TermWarnBadge.Text = $"WRN: {_logBuffer.WarnCount}";
        TermErrBadge.Text = $"ERR: {_logBuffer.ErrorCount}";

        var text = _logBuffer.RenderText(ActiveTerminalFilter());
        DiagnosticTerminalBox.Text = text;
        if (AutoScrollToggle?.IsChecked == true && text.Length > 0)
            DiagnosticTerminalBox.CaretIndex = text.Length;
    }

    private void OnTerminalFilterChanged(object? sender, SelectionChangedEventArgs e) => RefreshTerminalView();

    private void OnFilterErrorsQuickClick(object? sender, RoutedEventArgs e)
    {
        TerminalFilterBox.SelectedIndex = TerminalFilterBox.SelectedIndex == 1 ? 0 : 1;
        ShowTerminalSubView(showTerminal: true);
        RefreshTerminalView();
    }

    private void OnShowTerminalViewClick(object? sender, RoutedEventArgs e) => ShowTerminalSubView(true);
    private void OnShowFramesViewClick(object? sender, RoutedEventArgs e) => ShowTerminalSubView(false);

    private void ShowTerminalSubView(bool showTerminal)
    {
        DiagnosticTerminalBox.IsVisible = showTerminal;
        FrameLogGrid.IsVisible = !showTerminal;

        ShowTerminalViewBtn.Background = new SolidColorBrush(Color.Parse(showTerminal ? "#0C4A6E" : "#1E293B"));
        ShowTerminalViewBtn.Foreground = new SolidColorBrush(Color.Parse(showTerminal ? "#38BDF8" : "#94A3B8"));
        ShowFramesViewBtn.Background = new SolidColorBrush(Color.Parse(!showTerminal ? "#0C4A6E" : "#1E293B"));
        ShowFramesViewBtn.Foreground = new SolidColorBrush(Color.Parse(!showTerminal ? "#38BDF8" : "#94A3B8"));
    }

    private async void OnCopyTerminalClick(object? sender, RoutedEventArgs e)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;

        string payload = DiagnosticTerminalBox.IsVisible
            ? (DiagnosticTerminalBox.Text ?? string.Empty)
            : string.Join(Environment.NewLine, _frameLog.Select(f => $"[{f.TimestampLocal}] {f.Operation} ({f.RoundTripMs}ms) | TX: {f.TxHex} | RX: {f.RxHex} | {f.Summary}"));

        await clipboard.SetTextAsync(payload);
        CopyTerminalBtn.Content = "✓ Copied";
        await Task.Delay(1200);
        CopyTerminalBtn.Content = "Copy All";
    }

    private async void OnSaveLogClick(object? sender, RoutedEventArgs e)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save Industrial Diagnostic Terminal Log",
            SuggestedFileName = $"PlcInspector_{DateTime.Now:yyyyMMdd_HHmmss}.log",
            DefaultExtension = "log"
        });
        if (file is null) return;

        await using var stream = await file.OpenWriteAsync();
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(_logBuffer.RenderText("ALL"));
        Log(DiagnosticSeverity.Info, "APP", $"Diagnostic log exported to {file.Name}.");
    }

    private void OnClearTerminalClick(object? sender, RoutedEventArgs e)
    {
        _logBuffer.Clear();
        _frameLog.Clear();
        RefreshTerminalView();
    }

    private void OnToggleTerminalVisibilityClick(object? sender, RoutedEventArgs e)
    {
        _terminalVisible = !_terminalVisible;
        TerminalDockBorder.IsVisible = _terminalVisible;
        TerminalSplitter.IsVisible = _terminalVisible;
        RestoreTerminalBtn.IsVisible = !_terminalVisible;
        RootGrid.RowDefinitions[2].Height = _terminalVisible ? new GridLength(5) : new GridLength(0);
        RootGrid.RowDefinitions[3].Height = _terminalVisible ? new GridLength(190) : new GridLength(0);
    }

    private void UpdateModbusConnectionUi()
    {
        bool connected = _modbusSession.IsConnected;
        ModbusConnectButton.Content = connected ? "Disconnect" : "Connect";
        ModbusConnectButton.Classes.Remove(connected ? "Primary" : "Danger");
        if (!ModbusConnectButton.Classes.Contains(connected ? "Danger" : "Primary"))
            ModbusConnectButton.Classes.Add(connected ? "Danger" : "Primary");

        ModbusConnBadge.Background = new SolidColorBrush(Color.Parse(connected ? "#064E3B" : "#1E293B"));
        ModbusConnBadge.BorderBrush = new SolidColorBrush(Color.Parse(connected ? "#10B981" : "#334155"));
        ModbusConnText.Text = connected ? $"● MODBUS: {_modbusSession.Endpoint}" : "○ MODBUS: DISCONNECTED";
        ModbusConnText.Foreground = new SolidColorBrush(Color.Parse(connected ? "#34D399" : "#94A3B8"));

        if (!connected)
            RttStatusText.Text = "RTT: —";
    }

    private void UpdateS7ConnectionUi()
    {
        bool connected = _s7Session.IsConnected;
        S7ConnectButton.Content = connected ? "Disconnect S7" : "Connect S7";
        S7ConnectButton.Classes.Remove(connected ? "Primary" : "Danger");
        if (!S7ConnectButton.Classes.Contains(connected ? "Danger" : "Primary"))
            S7ConnectButton.Classes.Add(connected ? "Danger" : "Primary");

        S7ConnBadge.Background = new SolidColorBrush(Color.Parse(connected ? "#064E3B" : "#1E293B"));
        S7ConnBadge.BorderBrush = new SolidColorBrush(Color.Parse(connected ? "#10B981" : "#334155"));
        S7ConnText.Text = connected ? $"● S7: {_s7Session.Endpoint}" : "○ S7: DISCONNECTED";
        S7ConnText.Foreground = new SolidColorBrush(Color.Parse(connected ? "#34D399" : "#94A3B8"));
    }

    private async Task<bool> EnsureModbusConnectedAsync(string host, int port)
    {
        if (_modbusSession.IsConnected &&
            string.Equals(_modbusSession.Host, host, StringComparison.OrdinalIgnoreCase) &&
            _modbusSession.Port == port)
        {
            return true;
        }

        try
        {
            Log(DiagnosticSeverity.Info, "MODBUS", $"Opening TCP session to {host}:{port}...");
            await _modbusSession.ConnectAsync(host, port);
            UpdateModbusConnectionUi();
            Log(DiagnosticSeverity.Ok, "MODBUS", $"Connected to {host}:{port} (persistent TCP session established).");
            return true;
        }
        catch (Exception ex)
        {
            UpdateModbusConnectionUi();
            RttStatusText.Text = "RTT: ERR";
            ushort start = ushort.TryParse(ModbusStartBox.Text, out var st) ? st : (ushort)0;
            Log(DiagnosticSeverity.Error, "MODBUS", DiagnosticErrorFormatter.FormatModbusError(ex, host, port, start));
            return false;
        }
    }

    private async void OnModbusConnectToggleClick(object? sender, RoutedEventArgs e)
    {
        if (_modbusSession.IsConnected)
        {
            string prev = _modbusSession.Endpoint;
            _pollTimer.Stop();
            AutoPollToggle.IsChecked = false;
            _modbusSession.Disconnect();
            UpdateModbusConnectionUi();
            Log(DiagnosticSeverity.Info, "MODBUS", $"Disconnected cleanly from {prev}.");
        }
        else
        {
            string host = (ModbusHostBox.Text ?? "127.0.0.1").Trim();
            int port = int.TryParse(ModbusPortBox.Text, out var p) ? p : 502;
            ModbusConnectButton.IsEnabled = false;
            try
            {
                if (await EnsureModbusConnectedAsync(host, port))
                    await PollModbusOnceAsync();
            }
            finally
            {
                ModbusConnectButton.IsEnabled = true;
            }
        }
    }

    private void BuildBitLedStrip()
    {
        BitLedGrid.Children.Clear();
        _bitLedBorders.Clear();
        _bitLedValues.Clear();

        for (int bit = 15; bit >= 0; bit--)
        {
            var bitLabel = new TextBlock
            {
                Text = $"B{bit}",
                FontSize = 9.5,
                Foreground = new SolidColorBrush(Color.Parse("#94A3B8")),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var bitVal = new TextBlock
            {
                Text = "0",
                FontSize = 13,
                FontWeight = FontWeight.Bold,
                FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"),
                Foreground = new SolidColorBrush(Color.Parse("#64748B")),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var stack = new StackPanel { Spacing = 1, HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(bitLabel);
            stack.Children.Add(bitVal);

            var cell = new Border
            {
                Margin = new Thickness(2.5, 0),
                Padding = new Thickness(3, 4),
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(Color.Parse("#0F172A")),
                BorderBrush = new SolidColorBrush(Color.Parse("#334155")),
                BorderThickness = new Thickness(1),
                Child = stack
            };

            _bitLedBorders.Add(cell);
            _bitLedValues.Add(bitVal);
            BitLedGrid.Children.Add(cell);
        }
    }

    private void UpdateBitLeds(RegisterInspectionRow? row)
    {
        if (row is null) return;

        BitInspectorTitle.Text = row.IsBitPoint
            ? $"Bit Point Inspector — Offset {row.Offset} ({row.ModiconAddress})  |  State: {row.Hex}"
            : $"16-Bit Register Inspector — Offset {row.Offset} ({row.ModiconAddress})  |  Hex: {row.Hex}  |  UInt16: {row.RawUInt16}  |  Int16: {row.SignedInt16}";

        ushort val = row.RawUInt16;
        for (int i = 0; i < 16; i++)
        {
            int bitPos = 15 - i;
            bool isOn = ((val >> bitPos) & 1) == 1;
            _bitLedValues[i].Text = isOn ? "1" : "0";
            _bitLedValues[i].Foreground = new SolidColorBrush(Color.Parse(isOn ? "#34D399" : "#475569"));
            _bitLedBorders[i].Background = new SolidColorBrush(Color.Parse(isOn ? "#064E3B" : "#0F172A"));
            _bitLedBorders[i].BorderBrush = new SolidColorBrush(Color.Parse(isOn ? "#10B981" : "#1E293B"));
        }
    }

    private void OnPollRateChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_pollTimer is null || PollRateBox is null) return;
        int ms = PollRateBox.SelectedIndex switch
        {
            0 => 250,
            1 => 500,
            2 => 1000,
            3 => 2000,
            _ => 500
        };
        _pollTimer.Interval = TimeSpan.FromMilliseconds(ms);
    }

    private void OnWriteFuncChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (WriteValueBox is null || WriteEndianBox is null) return;

        bool needsEndian = WriteFuncBox.SelectedIndex is 4 or 5;
        WriteEndianBox.IsEnabled = needsEndian;

        WriteValueBox.Watermark = WriteFuncBox.SelectedIndex switch
        {
            0 => "1 / 0 / true / false",
            1 => "e.g. 1234, -50, or 0xA500",
            2 => "e.g. 1,0,1,1,0",
            3 => "e.g. 100,200,0x00FF",
            4 => "e.g. 72.50",
            5 => "e.g. 125000",
            _ => "value"
        };
    }

    private async void OnToggleSimulatorClick(object? sender, RoutedEventArgs e)
    {
        if (_simulator.IsRunning)
        {
            _pollTimer.Stop();
            AutoPollToggle.IsChecked = false;
            if (_modbusSession.IsConnected && _modbusSession.Port == _simulator.BoundPort)
            {
                _modbusSession.Disconnect();
                UpdateModbusConnectionUi();
            }
            await _simulator.StopAsync();
            ModbusPortBox.Text = _portBeforeSim;
            ToggleSimButton.Content = "▶ Simulator";
            ToggleSimButton.Classes.Remove("Danger");
            ToggleSimButton.Classes.Add("Success");
            SimStatusBadge.Background = new SolidColorBrush(Color.Parse("#1E293B"));
            SimStatusText.Text = "SIMULATOR: OFF";
            SimStatusText.Foreground = new SolidColorBrush(Color.Parse("#94A3B8"));
            Log(DiagnosticSeverity.Info, "SIM", $"Built-in Modbus TCP simulator stopped (Port restored to {_portBeforeSim}).");
        }
        else
        {
            StartSimulatorInternal();
            await PollModbusOnceAsync();
            AutoPollToggle.IsChecked = true;
            _pollTimer.Start();
        }
    }

    private void StartSimulatorInternal()
    {
        _portBeforeSim = string.IsNullOrWhiteSpace(ModbusPortBox.Text) ? "502" : ModbusPortBox.Text.Trim();
        byte slave = byte.TryParse(ModbusSlaveBox.Text, out var s) ? s : (byte)1;

        try
        {
            _simulator.Start(5020, slave, enableAutoTelemetry: true);
        }
        catch
        {
            _simulator.Start(0, slave, enableAutoTelemetry: true);
        }

        ModbusHostBox.Text = "127.0.0.1";
        ModbusPortBox.Text = _simulator.BoundPort.ToString(CultureInfo.InvariantCulture);

        ToggleSimButton.Content = "■ Stop Sim";
        ToggleSimButton.Classes.Remove("Success");
        ToggleSimButton.Classes.Add("Danger");
        SimStatusBadge.Background = new SolidColorBrush(Color.Parse("#064E3B"));
        SimStatusText.Text = $"● SIM :{_simulator.BoundPort}";
        SimStatusText.Foreground = new SolidColorBrush(Color.Parse("#34D399"));
        Log(DiagnosticSeverity.Ok, "SIM", $"Built-in NModbus TCP slave listening on 127.0.0.1:{_simulator.BoundPort} (Slave {slave}, FC01–FC16).");
    }

    private async void OnModbusPollOnceClick(object? sender, RoutedEventArgs e) => await PollModbusOnceAsync();

    private void OnAutoPollToggled(object? sender, RoutedEventArgs e)
    {
        if (AutoPollToggle.IsChecked == true)
        {
            Log(DiagnosticSeverity.Info, "MODBUS", $"Auto-Poll started ({_pollTimer.Interval.TotalMilliseconds:F0} ms interval).");
            _pollTimer.Start();
        }
        else
        {
            _pollTimer.Stop();
            Log(DiagnosticSeverity.Info, "MODBUS", "Auto-Poll paused.");
        }
    }

    private ModbusReadFunction SelectedReadFunction() => ModbusFuncBox.SelectedIndex switch
    {
        0 => ModbusReadFunction.ReadCoilsFc01,
        1 => ModbusReadFunction.ReadDiscreteInputsFc02,
        2 => ModbusReadFunction.ReadHoldingRegistersFc03,
        3 => ModbusReadFunction.ReadInputRegistersFc04,
        _ => ModbusReadFunction.ReadHoldingRegistersFc03
    };

    private EndianOrder SelectedWriteEndian() => WriteEndianBox.SelectedIndex switch
    {
        1 => EndianOrder.Cdab,
        2 => EndianOrder.Badc,
        3 => EndianOrder.Dcba,
        _ => EndianOrder.Abcd
    };

    private async Task PollModbusOnceAsync()
    {
        if (_isPolling) return;
        _isPolling = true;
        string host = (ModbusHostBox.Text ?? "127.0.0.1").Trim();
        int port = int.TryParse(ModbusPortBox.Text, out var p) ? p : 502;
        ushort start = ushort.TryParse(ModbusStartBox.Text, out var st) ? st : (ushort)0;

        try
        {
            byte slave = byte.TryParse(ModbusSlaveBox.Text, out var s) ? s : (byte)1;
            ushort count = ushort.TryParse(ModbusCountBox.Text, out var cnt) ? cnt : (ushort)12;
            var func = SelectedReadFunction();

            if (!await EnsureModbusConnectedAsync(host, port))
                return;

            int prevSelected = ModbusGrid.SelectedIndex;
            var result = await _modbusSession.PollAsync(slave, func, start, count);

            ModbusGrid.ItemsSource = result.Rows;
            RecordModbusFrame(result.Frame, "MODBUS");

            if (prevSelected >= 0 && prevSelected < result.Rows.Count)
            {
                ModbusGrid.SelectedIndex = prevSelected;
                UpdateBitLeds(result.Rows[prevSelected]);
            }
            else if (result.Rows.Count > 0)
            {
                ModbusGrid.SelectedIndex = 0;
                UpdateBitLeds(result.Rows[0]);
            }

            RttStatusText.Text = $"RTT: {result.RoundTripMs} ms";
        }
        catch (ModbusOperationException mox)
        {
            UpdateModbusConnectionUi();
            _frameLog.Insert(0, mox.Frame);
            RttStatusText.Text = "RTT: ERR";
            Log(DiagnosticSeverity.Error, "MODBUS", DiagnosticErrorFormatter.FormatModbusError(mox, host, port, start));
            if (mox.Frame.TxHex != "—") Log(DiagnosticSeverity.Tx, "MODBUS", mox.Frame.TxHex);
            if (mox.Frame.RxHex != "—") Log(DiagnosticSeverity.Rx, "MODBUS", mox.Frame.RxHex);
        }
        catch (Exception ex)
        {
            UpdateModbusConnectionUi();
            RttStatusText.Text = "RTT: ERR";
            Log(DiagnosticSeverity.Error, "MODBUS", DiagnosticErrorFormatter.FormatModbusError(ex, host, port, start));
        }
        finally
        {
            _isPolling = false;
        }
    }

    private async void OnModbusWriteClick(object? sender, RoutedEventArgs e)
    {
        ModbusWriteButton.IsEnabled = false;
        string host = (ModbusHostBox.Text ?? "127.0.0.1").Trim();
        int port = int.TryParse(ModbusPortBox.Text, out var p) ? p : 502;
        ushort addr = ushort.TryParse(WriteAddrBox.Text, out var a) ? a : (ushort)0;

        try
        {
            byte slave = byte.TryParse(ModbusSlaveBox.Text, out var s) ? s : (byte)1;
            string rawVal = (WriteValueBox.Text ?? string.Empty).Trim();

            if (!await EnsureModbusConnectedAsync(host, port))
                return;

            ModbusWriteResult res = WriteFuncBox.SelectedIndex switch
            {
                0 => await _modbusSession.WriteSingleCoilAsync(slave, addr, ParseBoolToken(rawVal)),
                1 => await _modbusSession.WriteSingleRegisterAsync(slave, addr, ParseUShortToken(rawVal)),
                2 => await _modbusSession.WriteMultipleCoilsAsync(slave, addr, ParseBoolList(rawVal)),
                3 => await _modbusSession.WriteMultipleRegistersAsync(slave, addr, ParseUShortList(rawVal)),
                4 => await _modbusSession.WriteFloat32Async(slave, addr,
                        float.Parse(rawVal, CultureInfo.InvariantCulture), SelectedWriteEndian()),
                5 => await _modbusSession.WriteInt32Async(slave, addr,
                        int.Parse(rawVal, CultureInfo.InvariantCulture), SelectedWriteEndian()),
                _ => throw new InvalidOperationException("Unsupported write function.")
            };

            RecordModbusFrame(res.Frame, "MODBUS");
            RttStatusText.Text = $"RTT: {res.RoundTripMs} ms";
            await PollModbusOnceAsync();
        }
        catch (ModbusOperationException mox)
        {
            UpdateModbusConnectionUi();
            _frameLog.Insert(0, mox.Frame);
            RttStatusText.Text = "RTT: ERR";
            Log(DiagnosticSeverity.Error, "MODBUS", DiagnosticErrorFormatter.FormatModbusError(mox, host, port, addr));
            if (mox.Frame.TxHex != "—") Log(DiagnosticSeverity.Tx, "MODBUS", mox.Frame.TxHex);
            if (mox.Frame.RxHex != "—") Log(DiagnosticSeverity.Rx, "MODBUS", mox.Frame.RxHex);
        }
        catch (Exception ex)
        {
            Log(DiagnosticSeverity.Warn, "MODBUS", $"Write input validation error: {ex.Message}");
        }
        finally
        {
            ModbusWriteButton.IsEnabled = true;
        }
    }

    private static bool ParseBoolToken(string token) => token.Trim().ToLowerInvariant() switch
    {
        "1" or "true" or "on" or "yes" => true,
        "0" or "false" or "off" or "no" => false,
        _ => throw new FormatException($"Expected 1/0 or true/false, got '{token}'.")
    };

    private static bool[] ParseBoolList(string csv)
    {
        var parts = csv.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) throw new FormatException("Provide comma-separated coil values, e.g. 1,0,1,1");
        return parts.Select(ParseBoolToken).ToArray();
    }

    private static ushort ParseUShortToken(string token)
    {
        var t = token.Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return ushort.Parse(t[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        if (t.StartsWith("-", StringComparison.Ordinal))
            return unchecked((ushort)short.Parse(t, CultureInfo.InvariantCulture));
        return ushort.Parse(t, CultureInfo.InvariantCulture);
    }

    private static ushort[] ParseUShortList(string csv)
    {
        var parts = csv.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) throw new FormatException("Provide comma-separated register values, e.g. 100,200,0x1A");
        return parts.Select(ParseUShortToken).ToArray();
    }

    private void OnModbusSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ModbusGrid.SelectedItem is RegisterInspectionRow row)
        {
            UpdateBitLeds(row);
            WriteAddrBox.Text = row.Offset.ToString(CultureInfo.InvariantCulture);
        }
    }

    private void OnS7CpuChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (S7RackBox is null || S7SlotBox is null) return;
        var cpu = SelectedCpuType();
        var (rack, slot) = S7LiveProbe.GetDefaultRackSlot(cpu);
        S7RackBox.Text = rack.ToString(CultureInfo.InvariantCulture);
        S7SlotBox.Text = slot.ToString(CultureInfo.InvariantCulture);
    }

    private CpuType SelectedCpuType() => S7CpuBox.SelectedIndex switch
    {
        1 => CpuType.S71200,
        2 => CpuType.S7300,
        3 => CpuType.S7400,
        _ => CpuType.S71500
    };

    private async void OnS7ConnectToggleClick(object? sender, RoutedEventArgs e)
    {
        if (_s7Session.IsConnected)
        {
            string prev = _s7Session.Endpoint;
            _s7Session.Disconnect();
            UpdateS7ConnectionUi();
            Log(DiagnosticSeverity.Info, "S7", $"Disconnected cleanly from Siemens S7 PLC {prev}.");
            return;
        }

        S7ConnectButton.IsEnabled = false;
        string ip = (S7IpBox.Text ?? "192.168.0.1").Trim();
        short rack = short.TryParse(S7RackBox.Text, out var r) ? r : (short)0;
        short slot = short.TryParse(S7SlotBox.Text, out var sl) ? sl : (short)1;
        try
        {
            Log(DiagnosticSeverity.Info, "S7", $"Connecting to {SelectedCpuType()} at {ip}:102 (Rack {rack}, Slot {slot})...");
            await _s7Session.ConnectAsync(SelectedCpuType(), ip, rack, slot);
            UpdateS7ConnectionUi();
            Log(DiagnosticSeverity.Ok, "S7", $"Connected to {SelectedCpuType()} at {_s7Session.Endpoint}.");
        }
        catch (Exception ex)
        {
            UpdateS7ConnectionUi();
            Log(DiagnosticSeverity.Error, "S7", $"S7 ISO-on-TCP connect failed ({ip} R{rack}/S{slot}): {ex.Message}");
        }
        finally
        {
            S7ConnectButton.IsEnabled = true;
        }
    }

    private async void OnS7PollClick(object? sender, RoutedEventArgs e)
    {
        S7PollButton.IsEnabled = false;
        string ip = (S7IpBox.Text ?? "192.168.0.1").Trim();
        short rack = short.TryParse(S7RackBox.Text, out var r) ? r : (short)0;
        short slot = short.TryParse(S7SlotBox.Text, out var sl) ? sl : (short)1;
        try
        {
            if (!_s7Session.IsConnected)
            {
                await _s7Session.ConnectAsync(SelectedCpuType(), ip, rack, slot);
                UpdateS7ConnectionUi();
                Log(DiagnosticSeverity.Ok, "S7", $"Connected to {SelectedCpuType()} at {_s7Session.Endpoint}.");
            }

            var tags = (S7TagsBox.Text ?? string.Empty)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var results = await _s7Session.PollTagsAsync(tags);
            S7ResultsGrid.ItemsSource = results;
            int errCnt = results.Count(x => x.Status != "OK");
            if (errCnt > 0)
            {
                foreach (var failed in results.Where(x => x.Status != "OK"))
                    Log(DiagnosticSeverity.Warn, "S7", $"Tag {failed.Address} failed: {failed.Status}");
            }
            Log(DiagnosticSeverity.Ok, "S7", $"Polled {results.Count} tags from {_s7Session.Endpoint} ({results.Count - errCnt} OK, {errCnt} errors).");
        }
        catch (Exception ex)
        {
            UpdateS7ConnectionUi();
            Log(DiagnosticSeverity.Error, "S7", $"S7 poll failed ({ip}): {ex.Message}");
            S7ResultsGrid.ItemsSource = new[]
            {
                new S7TagProbeResult("Connection", "—", "—", ex.Message, 0)
            };
        }
        finally
        {
            S7PollButton.IsEnabled = true;
        }
    }

    private void OnAnalyzeDbClick(object? sender, RoutedEventArgs e) => RunDbAnalysis();

    private void OnLoadSampleDbClick(object? sender, RoutedEventArgs e)
    {
        DbSourceBox.Text = TiaDbAnalyzer.SampleProcessDbSource;
        RunDbAnalysis();
    }

    private async void OnOpenDbFileClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open Siemens TIA Portal SCL Data Block (.db)",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("TIA Portal Data Block") { Patterns = ["*.db", "*.scl", "*.txt"] }
            ]
        });

        if (files.Count == 0) return;
        await using var stream = await files[0].OpenReadAsync();
        using var reader = new StreamReader(stream);
        DbSourceBox.Text = await reader.ReadToEndAsync();
        Log(DiagnosticSeverity.Info, "TIA-DB", $"Loaded .db source file: {files[0].Name}");
        RunDbAnalysis();
    }

    private async void OnExportDbCsvClick(object? sender, RoutedEventArgs e)
    {
        if (_lastDbReport is null) RunDbAnalysis();
        if (_lastDbReport is null) return;

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export S7 DB Offset Table to CSV",
            SuggestedFileName = $"{_lastDbReport.BlockName}_Offsets.csv",
            DefaultExtension = "csv"
        });

        if (file is null) return;
        await using var stream = await file.OpenWriteAsync();
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(TiaDbAnalyzer.ExportCsv(_lastDbReport));
        Log(DiagnosticSeverity.Ok, "TIA-DB", $"Exported {_lastDbReport.Fields.Count} S7 DB offsets to {file.Name}.");
    }

    private void OnCheckOverlapsClick(object? sender, RoutedEventArgs e)
    {
        var pairs = new List<(string TagName, string S7Address)>();
        foreach (var line in (OverlapAuditBox.Text ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split([';', ',', '='], StringSplitOptions.TrimEntries);
            if (parts.Length >= 2)
                pairs.Add((parts[0], parts[1]));
        }

        var conflicts = TiaDbAnalyzer.DetectExternalTagConflicts(pairs);
        if (conflicts.Count > 0)
        {
            ConflictBanner.IsVisible = true;
            ConflictBannerText.Text = $"⚠ {conflicts.Count} ADDRESS CONFLICT(S) DETECTED:\n" +
                string.Join('\n', conflicts.Select(c => $"  • {c.TagA} ({c.AddressA}) ↔ {c.TagB} ({c.AddressB}) — {c.Description}"));
            foreach (var c in conflicts)
                Log(DiagnosticSeverity.Error, "TIA-DB", $"Address Overlap: {c.TagA} ({c.AddressA}) <-> {c.TagB} ({c.AddressB}) — {c.Description}");
        }
        else
        {
            ConflictBanner.IsVisible = false;
            Log(DiagnosticSeverity.Ok, "TIA-DB", $"External SCADA/HMI overlap audit passed: 0 conflicts across {pairs.Count} tags.");
        }
    }

    private void RunDbAnalysis()
    {
        int dbNum = int.TryParse(DbNumberBox.Text, out var n) && n > 0 ? n : 10;
        var report = TiaDbAnalyzer.Analyze(DbSourceBox.Text ?? string.Empty, dbNum);
        _lastDbReport = report;
        DbOffsetsGrid.ItemsSource = report.Fields;

        string layout = report.IsOptimized ? "Optimized (symbolic only)" : "Non-Optimized (absolute S7 offsets)";
        DbSummaryText.Text = $"{report.BlockName} (DB{report.DbNumber})  |  {layout}  |  {report.Fields.Count} fields  |  {report.TotalByteLength} bytes";

        if (report.Conflicts.Count > 0)
        {
            ConflictBanner.IsVisible = true;
            ConflictBannerText.Text = string.Join('\n', report.Conflicts.Select(c => $"{c.TagA} vs {c.TagB}: {c.Description}"));
            Log(DiagnosticSeverity.Warn, "TIA-DB", $"Analyzed {report.BlockName} (DB{report.DbNumber}): {report.Conflicts.Count} conflict(s) found.");
        }
        else
        {
            ConflictBanner.IsVisible = false;
            Log(DiagnosticSeverity.Ok, "TIA-DB", $"Analyzed {report.BlockName} (DB{report.DbNumber}): {report.Fields.Count} fields, {report.TotalByteLength} bytes, 0 overlaps.");
        }
    }
}
