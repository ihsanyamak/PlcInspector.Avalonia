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
using PlcInspector.Core.Modbus;
using PlcInspector.Core.Siemens;
using PlcInspector.Core.Simulation;
using S7.Net;

namespace PlcInspector.App;

public partial class MainWindow : Window
{
    private const int MaxFrameHistory = 80;
    private readonly EmbeddedModbusSimulator _simulator = new();
    private readonly DispatcherTimer _pollTimer;
    private readonly List<Border> _bitLedBorders = [];
    private readonly List<TextBlock> _bitLedValues = [];
    private readonly ObservableCollection<ModbusFrameCapture> _frameLog = [];
    private bool _isPolling;
    private string _portBeforeSim = "502";
    private DbAnalysisReport? _lastDbReport;

    public MainWindow()
    {
        InitializeComponent();
        BuildBitLedStrip();
        FrameLogGrid.ItemsSource = _frameLog;

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _pollTimer.Tick += async (_, _) => await PollModbusOnceAsync();

        // Preload sample TIA Portal .db so Tab 3 is useful immediately on launch
        DbSourceBox.Text = TiaDbAnalyzer.SampleProcessDbSource;
        RunDbAnalysis();

        Opened += OnWindowOpened;
        Closing += async (_, _) =>
        {
            _pollTimer.Stop();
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

            // Showcase real FC05 coil write, FC16 Float32 CDAB write, and FC03 poll in TX/RX monitor
            var w1 = await ModbusLiveInspector.WriteSingleCoilAsync("127.0.0.1", _simulator.BoundPort, 1, 1, true);
            AppendFrame(w1.Frame);

            var w2 = await ModbusLiveInspector.WriteFloat32Async("127.0.0.1", _simulator.BoundPort, 1, 12, 84.50f, EndianOrder.Cdab);
            AppendFrame(w2.Frame);

            await PollModbusOnceAsync();

            // Select HR 6 (Status Bitmask) so the 16-bit LED strip lights up vibrantly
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

    private void AppendFrame(ModbusFrameCapture frame)
    {
        _frameLog.Insert(0, frame);
        while (_frameLog.Count > MaxFrameHistory)
            _frameLog.RemoveAt(_frameLog.Count - 1);
        FrameCountText.Text = $"{_frameLog.Count} frames";
    }

    private void OnClearFramesClick(object? sender, RoutedEventArgs e)
    {
        _frameLog.Clear();
        FrameCountText.Text = "0 frames";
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
            await _simulator.StopAsync();
            ModbusPortBox.Text = _portBeforeSim;
            ToggleSimButton.Content = "▶ Start Simulator";
            ToggleSimButton.Classes.Remove("Danger");
            ToggleSimButton.Classes.Add("Success");
            SimStatusBadge.Background = new SolidColorBrush(Color.Parse("#1E293B"));
            SimStatusText.Text = "SIMULATOR: STOPPED";
            SimStatusText.Foreground = new SolidColorBrush(Color.Parse("#94A3B8"));
            GlobalStatusText.Text = $"Built-in simulator stopped (Port restored to {_portBeforeSim}).";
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

        ToggleSimButton.Content = "■ Stop Simulator";
        ToggleSimButton.Classes.Remove("Success");
        ToggleSimButton.Classes.Add("Danger");
        SimStatusBadge.Background = new SolidColorBrush(Color.Parse("#064E3B"));
        SimStatusText.Text = $"● SIMULATOR LIVE 127.0.0.1:{_simulator.BoundPort}";
        SimStatusText.Foreground = new SolidColorBrush(Color.Parse("#34D399"));
        GlobalStatusText.Text = $"Built-in NModbus TCP slave active on 127.0.0.1:{_simulator.BoundPort} (Slave ID {slave}, FC01–FC16 ready).";
    }

    private async void OnModbusPollOnceClick(object? sender, RoutedEventArgs e) => await PollModbusOnceAsync();

    private void OnAutoPollToggled(object? sender, RoutedEventArgs e)
    {
        if (AutoPollToggle.IsChecked == true)
            _pollTimer.Start();
        else
            _pollTimer.Stop();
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
        try
        {
            string host = (ModbusHostBox.Text ?? "127.0.0.1").Trim();
            int port = int.TryParse(ModbusPortBox.Text, out var p) ? p : 502;
            byte slave = byte.TryParse(ModbusSlaveBox.Text, out var s) ? s : (byte)1;
            ushort start = ushort.TryParse(ModbusStartBox.Text, out var st) ? st : (ushort)0;
            ushort count = ushort.TryParse(ModbusCountBox.Text, out var cnt) ? cnt : (ushort)12;
            var func = SelectedReadFunction();

            int prevSelected = ModbusGrid.SelectedIndex;
            var result = await ModbusLiveInspector.PollAsync(host, port, slave, func, start, count);

            ModbusGrid.ItemsSource = result.Rows;
            AppendFrame(result.Frame);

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
            GlobalStatusText.Text = $"{result.Frame.Operation} OK from {host}:{port} (Slave {slave}) at {result.TimestampUtc.ToLocalTime():HH:mm:ss}.";
        }
        catch (ModbusOperationException mox)
        {
            AppendFrame(mox.Frame);
            RttStatusText.Text = "RTT: ERR";
            string hint = ushort.TryParse(ModbusStartBox.Text, out var st) && st >= 10001
                ? " (Hint: Modbus PDU offsets are 0-based — try Start = 0 for Modicon 40001/30001/10001)"
                : string.Empty;
            GlobalStatusText.Text = $"Modbus poll failed: {mox.Message}{hint}";
        }
        catch (Exception ex)
        {
            RttStatusText.Text = "RTT: ERR";
            GlobalStatusText.Text = $"Modbus poll failed: {ex.Message}";
        }
        finally
        {
            _isPolling = false;
        }
    }

    private async void OnModbusWriteClick(object? sender, RoutedEventArgs e)
    {
        ModbusWriteButton.IsEnabled = false;
        try
        {
            string host = (ModbusHostBox.Text ?? "127.0.0.1").Trim();
            int port = int.TryParse(ModbusPortBox.Text, out var p) ? p : 502;
            byte slave = byte.TryParse(ModbusSlaveBox.Text, out var s) ? s : (byte)1;
            ushort addr = ushort.TryParse(WriteAddrBox.Text, out var a) ? a : (ushort)0;
            string rawVal = (WriteValueBox.Text ?? string.Empty).Trim();

            ModbusWriteResult res = WriteFuncBox.SelectedIndex switch
            {
                0 => await ModbusLiveInspector.WriteSingleCoilAsync(host, port, slave, addr, ParseBoolToken(rawVal)),
                1 => await ModbusLiveInspector.WriteSingleRegisterAsync(host, port, slave, addr, ParseUShortToken(rawVal)),
                2 => await ModbusLiveInspector.WriteMultipleCoilsAsync(host, port, slave, addr, ParseBoolList(rawVal)),
                3 => await ModbusLiveInspector.WriteMultipleRegistersAsync(host, port, slave, addr, ParseUShortList(rawVal)),
                4 => await ModbusLiveInspector.WriteFloat32Async(host, port, slave, addr,
                        float.Parse(rawVal, CultureInfo.InvariantCulture), SelectedWriteEndian()),
                5 => await ModbusLiveInspector.WriteInt32Async(host, port, slave, addr,
                        int.Parse(rawVal, CultureInfo.InvariantCulture), SelectedWriteEndian()),
                _ => throw new InvalidOperationException("Unsupported write function.")
            };

            AppendFrame(res.Frame);
            RttStatusText.Text = $"RTT: {res.RoundTripMs} ms";
            GlobalStatusText.Text = $"Write succeeded: {res.Operation} ({res.RoundTripMs} ms).";

            // Refresh table immediately so the written value is visible right away
            await PollModbusOnceAsync();
        }
        catch (ModbusOperationException mox)
        {
            AppendFrame(mox.Frame);
            RttStatusText.Text = "RTT: ERR";
            GlobalStatusText.Text = $"Modbus write failed: {mox.Message}";
        }
        catch (Exception ex)
        {
            GlobalStatusText.Text = $"Write input/execution error: {ex.Message}";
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

    private async void OnS7PollClick(object? sender, RoutedEventArgs e)
    {
        S7PollButton.IsEnabled = false;
        try
        {
            string ip = (S7IpBox.Text ?? "192.168.0.1").Trim();
            short rack = short.TryParse(S7RackBox.Text, out var r) ? r : (short)0;
            short slot = short.TryParse(S7SlotBox.Text, out var sl) ? sl : (short)1;
            var tags = (S7TagsBox.Text ?? string.Empty)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            GlobalStatusText.Text = $"Connecting to Siemens {SelectedCpuType()} at {ip} (Rack {rack}, Slot {slot})...";
            var results = await S7LiveProbe.PollTagsAsync(SelectedCpuType(), ip, rack, slot, tags);
            S7ResultsGrid.ItemsSource = results;
            GlobalStatusText.Text = $"Siemens S7 poll complete ({results.Count} tags queried from {ip}).";
        }
        catch (Exception ex)
        {
            GlobalStatusText.Text = $"S7 connection error: {ex.Message}";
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
        GlobalStatusText.Text = $"Exported {_lastDbReport.Fields.Count} S7 DB offsets to {file.Name}.";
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
            GlobalStatusText.Text = $"External SCADA/HMI audit found {conflicts.Count} overlapping address(es).";
        }
        else
        {
            ConflictBanner.IsVisible = false;
            GlobalStatusText.Text = $"External audit passed: 0 overlaps across {pairs.Count} addresses.";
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
        }
        else
        {
            ConflictBanner.IsVisible = false;
        }
    }
}
