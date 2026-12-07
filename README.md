# PlcInspector.Avalonia

[![Build & Test](https://github.com/ihsanyamak/PlcInspector.Avalonia/actions/workflows/ci.yml/badge.svg)](https://github.com/ihsanyamak/PlcInspector.Avalonia/actions/workflows/ci.yml)
[![Avalonia 11](https://img.shields.io/badge/Avalonia%20UI-11.3-8B44AC)](https://avaloniaui.net/)
[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)

Cross-platform **Avalonia 11** desktop test and debugging tool for Modbus TCP, Siemens S7, and TIA Portal `.db` files. Supports full **Modbus TCP (`FC01`–`FC16`)** reading and writing with simultaneous **4-endian (`ABCD`, `CDAB`, `BADC`, `DCBA`)** decoding/encoding and a live **wire-level TX/RX MBAP Hex Frame Monitor**, probes **Siemens S7** PLCs over ISO-on-TCP, and analyzes **TIA Portal `.db`** offsets and SCADA/HMI address overlaps — complete with a **1-click built-in NModbus TCP Simulator** so you can try everything locally without hardware.

![PlcInspector.Avalonia Live Preview](docs/preview.png)

## Why This Tool Exists

During plant commissioning, integration engineers routinely lose hours guessing whether a third-party Modbus device encodes `Float32` values as `ABCD` (Big-Endian), `CDAB` (Word-Swap), `BADC` (Byte-Swap), or `DCBA` (Little-Endian), verifying exact MBAP frames on the wire, or hunting down overlapping `DBW`/`DBD` addresses between a Siemens TIA Portal Data Block and an external SCADA tag table. **PlcInspector** combines all 8 standard Modbus TCP read/write functions, all 4 endian interpretations, a 16-bit binary LED strip, and a live TX/RX frame sniffer in one lightweight desktop app.

## Features

- **Full Modbus TCP Read/Write Testing (`FC01`–`FC16`) & Persistent `Connect / Disconnect` Session**
  - Explicit persistent TCP **`Connect` / `Disconnect`** lifecycle (avoids socket churn on PLC connection tables) with live status badges and configurable Poll Rate (`250 ms` / `500 ms` / `1000 ms` / `2000 ms`, default Port `502`).
  - **Read functions:** `FC01` (Coils `0x`), `FC02` (Discrete Inputs `1x`), `FC03` (Holding Registers `4x`), and `FC04` (Input Registers `3x`).
  - **Write functions:** `FC05` (Single Coil), `FC06` (Single Register — decimal, negative Int16, or `0xHex`), `FC15` (Multiple Coils), `FC16` (Multiple Registers, plus direct **`Float32`** and **`Int32`** writing in any chosen `ABCD`/`CDAB`/`BADC`/`DCBA` byte/word order).
  - Decodes every register pair side by side into **UInt16**, **Int16**, **Hex**, **Float32 (`ABCD`, `CDAB`, `BADC`, `DCBA`)**, **Int32 (`ABCD`, `CDAB`)**, and **16-Bit Binary** with an interactive **16-Bit Binary LED Strip (`B15` → `B0`)**.
- **Resizable, Copyable Industrial Diagnostic Terminal & Live MBAP Frame Sniffer**
  - Shared bottom console across all 3 tabs with structured timestamped logs (`[HH:mm:ss.fff] [OK|WRN|ERR|TX|RX] [MODBUS|S7|TIA-DB]`), actionable Modbus Slave Exception (`0x01–0x0B`) & socket error decoding, severity/source filtering, native text selection (`Ctrl+C`), 1-click **`Copy All`**, **`Save .log`**, **`GridSplitter`** resize, and toggleable **`MBAP Frames (TX/RX)`** hex table.
- **1-Click Built-In Modbus TCP Simulator (`127.0.0.1`)**
  - Spins up a real in-process `NModbus` TCP Slave on `127.0.0.1:5020` serving all 4 Modbus memory tables (`0x` Coils, `1x` Discrete Inputs, `3x` Input Registers, `4x` Holding Registers) with live multi-endian telemetry.
- **Siemens S7 Live Tag Probe**
  - Connects to **S7-1500**, **S7-1200**, **S7-300**, and **S7-400** CPUs via `S7netplus` with automatic Rack/Slot defaults and per-tag round-trip latency and error isolation.
- **TIA Portal `.db` Offset & Conflict Analyzer**
  - Parses Non-Optimized SCL `.db` Data Blocks (including bit-packed `Bool`, 2-byte word/struct/array alignment, nested `STRUCT`, `Array[a..b]`, and `String[N]`), computes exact S7 addresses (`DBx.DBX/DBB/DBW/DBD`), audits external HMI/SCADA tag lists for byte/bit overlaps, and exports CSV.

## Quick Start

```bash
git clone https://github.com/ihsanyamak/PlcInspector.Avalonia.git
cd PlcInspector.Avalonia
dotnet run --project src/PlcInspector.App
```

Point **Host IP / Port** to any live Modbus TCP PLC or simulator (default `127.0.0.1:502`), or click **`▶ Start Simulator`** in the top toolbar to launch the built-in loopback Modbus TCP slave immediately.

## Build & Test

```bash
dotnet build --configuration Release
dotnet test --configuration Release --no-build --verbosity normal
```

The `xUnit` suite spins up the real `EmbeddedModbusSimulator` on an ephemeral `127.0.0.1` TCP port and verifies end-to-end `FC01`, `FC02`, `FC03`, `FC05`, `FC06`, `FC15`, `FC16`, 4-endian `Float32`/`Int32` round-trips, wire-level MBAP hex frame capture, and Siemens `.db` offset/overlap tests.

## Author

Built by **[İhsan Yamak](https://github.com/ihsanyamak)** — Automation & Industrial Software Engineer.
